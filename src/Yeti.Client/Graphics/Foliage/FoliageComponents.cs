using System.Numerics;
using Yeti.Scatter;

namespace Yeti.Graphics;

/// <summary>
/// Where a <see cref="FoliageLayer"/> places and culls its instances, named like
/// <see cref="ParticleSimulation"/>.
/// </summary>
public enum FoliagePlacement
{
    /// <summary>
    /// On the CPU, the default: tiles around the camera are placed once when they come into range and kept; each camera
    /// culls and picks levels per instance, and the instances are drawn instanced. Works on every backend.
    /// </summary>
    Cpu,

    /// <summary>
    /// On the GPU when it can run there: the device has compute and indirect draws (<c>GpuCaps.Compute</c>: native
    /// Vulkan and SDL3) and the quality tier allows GPU foliage (<see cref="RenderQuality.MaxGpuFoliageInstances"/>
    /// above 0). Then a compute pass places every candidate of the ring each frame, culls it against the frustum and
    /// last frame's depth (Hi-Z), picks its level and writes the instance lists the draws read indirectly. Otherwise on
    /// the CPU, quietly.
    /// </summary>
    Auto,

    /// <summary>Like <see cref="Auto"/>, but falling back to the CPU logs one warning (on raylib/OpenGL 3.3, which has no compute).</summary>
    Gpu,
}

/// <summary>
/// One kind of plant or object a <see cref="FoliageLayer"/> scatters: a <see cref="ScatterPrototype"/> (geometry and
/// levels of detail, material, draw and fade distance, shadow flags) with how often it is picked and how it moves in
/// the wind.
/// </summary>
/// <remarks>Create it with <c>new FoliagePrototype(prototype)</c> for the defaults: weight 1, stiffness 1, bend height from the mesh.</remarks>
public struct FoliagePrototype
{
    /// <summary>
    /// The geometry, levels, material and distances. Its <see cref="ScatterPrototype.CastShadows"/> counts only when the
    /// layer casts (<see cref="FoliageLayer.CastShadows"/>). <see cref="ScatterPrototype.FadeAsOccluder"/> and the LOD
    /// group's <see cref="LodGroup.Hysteresis"/> are not used by foliage (instances aren't kept from frame to frame on
    /// the GPU): use <see cref="LodGroup.FadeBand"/> to hide level changes.
    /// </summary>
    public ScatterPrototype Prototype;

    /// <summary>The relative chance of picking it among the layer's prototypes (0 never). Default 1.</summary>
    [Range(0)]
    public float Weight;

    /// <summary>
    /// How hard the wind and interactors bend it: displacements are divided by it. 1 (the default) for grass; trees take
    /// about 8 to 20. Must be positive; 0 or less doesn't move at all.
    /// </summary>
    [Range(0)]
    public float Stiffness;

    /// <summary>
    /// The object-space height (meters, before the instance's scale) over which the bend grows from nothing at the root
    /// to full. 0 (the default) uses the top of the level-0 mesh's bounds.
    /// </summary>
    [Range(0), Unit(FieldUnit.Meters)]
    public float BendHeight;

    /// <summary>
    /// The width (meters, before the instance's scale) of the prototype's thinnest blades or leaves, for distance-aware
    /// blade width (<see cref="FoliageSettings.MinBladePixels"/>): where a blade would be drawn thinner than that many
    /// pixels, the instance widens across and dithers to keep its coverage. 0 (the default) turns it off for this
    /// prototype. For grass, about the blade's width at its middle.
    /// </summary>
    [Range(0), Unit(FieldUnit.Meters), Step(0.001)]
    public float BladeWidth;

    /// <summary>
    /// How much the plants around an instance shade its base, 0..1: the ambient light and the reflections darken
    /// from <c>1 - RootOcclusion</c> at the root to none at <see cref="BendHeight"/>, the reflections by view angle and
    /// roughness (specular occlusion), so dense grass loses the open sky's sheen low down. Native Vulkan backend only.
    /// 0 (the default) none.
    /// </summary>
    [Range(0, 1)]
    public float RootOcclusion;

    /// <summary>
    /// The prototype's branch bend and leaf flutter in the world's <see cref="Graphics.Wind"/> (on top of the bend
    /// from the root that <see cref="Stiffness"/> and <see cref="FoliageSettings"/> give): <see cref="WindResponse.Branch"/>,
    /// <see cref="WindResponse.Flutter"/>, the height (0: <see cref="BendHeight"/>) and the vertex-colour weights;
    /// <see cref="WindResponse.Trunk"/> is ignored. Off (the default). Native Vulkan backend only.
    /// </summary>
    public WindResponse Wind;

    /// <summary>A prototype with the defaults (weight 1, stiffness 1, bend height from the mesh).</summary>
    public FoliagePrototype(ScatterPrototype prototype)
    {
        Prototype = prototype;
        Weight = 1f;
        Stiffness = 1f;
    }

    /// <summary>The defaults, with no geometry yet.</summary>
    public FoliagePrototype() : this(new ScatterPrototype())
    {
    }
}

/// <summary>
/// Procedural foliage on a terrain: grass, flowers, bushes or trees scattered in a ring around each 3D
/// camera by the same rules as the scatter brush (<see cref="ScatterBrushSettings"/>: density, height and slope limits,
/// yaw, scale, lean and offset), with a seeded, stratified jitter, so a scene places the same plants in the same spots
/// on every machine and on the CPU and GPU paths alike. Instances aren't entities and aren't saved: they are rebuilt from
/// the rules. Put it on the entity with the <see cref="Yeti.Terrains.Terrain"/>, or on a child of it (one layer per
/// entity).
/// </summary>
/// <remarks>
/// <para><b>Placement.</b> The world is cut into square tiles of <see cref="TileSize"/>; a tile has n×n candidates, one in
/// each cell of an n×n grid at a random spot (n is the smallest that reaches the density), each kept with the chance
/// that makes the rule's <see cref="ScatterBrushSettings.Density"/>, times the <see cref="DensityMap"/> and the terrain
/// layer weight (<see cref="TerrainLayer"/>) under it. <see cref="ScatterBrushSettings.Radius"/> and
/// <see cref="ScatterBrushSettings.Spacing"/> don't apply: the grid spaces instances evenly.</para>
/// <para><b>Drawing.</b> Each instance picks its prototype's level per camera (screen size or distance, with the
/// crossfade band and impostor of its <see cref="LodGroup"/>), fades out over the prototype's
/// <see cref="ScatterPrototype.FadeDistance"/>, sways in the wind (<see cref="FoliageSettings"/>) and bends away from
/// <see cref="FoliageInteractor"/>s. <see cref="FoliageExclusion"/>s keep it clear of paths and buildings.</para>
/// <para><b>Where it runs</b>: <see cref="Placement"/> (CPU by default; GPU compute on native Vulkan and SDL3 when asked).</para>
/// </remarks>
public struct FoliageLayer : IComponent
{
    /// <summary>The most prototypes in one layer: 8.</summary>
    public const int MaxPrototypes = 8;

    /// <summary>The prototypes (up to <see cref="MaxPrototypes"/>), picked by <see cref="FoliagePrototype.Weight"/>.</summary>
    public FoliagePrototype[]? Prototypes;

    /// <summary>
    /// The placement rules. Density is instances per square meter (grass: 10 to 60; trees: 0.01 to 0.1). Radius and
    /// spacing are ignored (see the remarks).
    /// </summary>
    public ScatterBrushSettings Rules;

    /// <summary>The seed: another seed places the same density elsewhere. Default 1.</summary>
    public uint Seed;

    /// <summary>Where it is placed and culled. <see cref="FoliagePlacement.Cpu"/> by default.</summary>
    public FoliagePlacement Placement;

    /// <summary>
    /// The ring's radius around each camera (meters, on XZ): nothing is placed beyond it. 0 (the default) uses the
    /// largest <see cref="ScatterPrototype.DrawDistance"/> of the prototypes, or <see cref="FoliageSettings.DefaultDistance"/>
    /// when one has none. Scaled by the quality tier (<see cref="RenderQuality.FoliageDistance"/>) and
    /// <see cref="FoliageSettings.DistanceScale"/>, like the prototypes' draw distances.
    /// </summary>
    [Range(0), Unit(FieldUnit.Meters)]
    public float Distance;

    /// <summary>The tile size (meters). Default 8. Smaller tiles follow the ring more closely; larger ones are fewer.</summary>
    [Unit(FieldUnit.Meters)]
    public float TileSize;

    /// <summary>
    /// A terrain texture layer (0..7) whose splat weight multiplies the density (grass only where the terrain is grassy),
    /// or -1 (the default) for none.
    /// </summary>
    [Range(-1, 7)]
    public int TerrainLayer;

    /// <summary>A density map (0..1 over a world rectangle) that multiplies the density, or null (the default) for none.</summary>
    public FoliageDensityMap? DensityMap;

    /// <summary>
    /// Whether the layer casts shadows (each prototype's own <see cref="ScatterPrototype.CastShadows"/> must be on too).
    /// Off by default: dense grass doesn't cast. Trees turn it on, and are drawn into every shadow map.
    /// </summary>
    public bool CastShadows;

    /// <summary>The draw layer (0..31) tested against <see cref="Camera3D.LayerMask"/>. 0 by default.</summary>
    [Range(0, 31)]
    public int Layer;

    /// <summary>Which bit (0..31) of a <see cref="FoliageExclusion.Mask"/> applies to this layer. 0 by default.</summary>
    [Range(0, 31)]
    public int ExclusionGroup;

    /// <summary>A layer with the defaults (no prototypes yet).</summary>
    public FoliageLayer()
    {
        Rules = new ScatterBrushSettings();
        Seed = 1;
        TileSize = 8f;
        TerrainLayer = -1;
    }

    /// <summary>A layer of <paramref name="prototypes"/> placed by <paramref name="rules"/>.</summary>
    public FoliageLayer(ScatterBrushSettings rules, params FoliagePrototype[] prototypes) : this()
    {
        Rules = rules;
        Prototypes = prototypes;
    }
}

/// <summary>
/// Something foliage bends away from: a player, an animal, a vehicle. Its position is the entity's transform;
/// grass within <see cref="Radius"/> leans away from it, and springs back over
/// <see cref="FoliageSettings.InteractionRecovery"/> after it has passed. At most
/// <see cref="FoliageSettings.MaxInteractors"/> count each frame (the live ones first, then the freshest trails).
/// </summary>
public struct FoliageInteractor : IComponent
{
    /// <summary>The reach on XZ (meters). Default 1.</summary>
    [Range(0), Unit(FieldUnit.Meters)]
    public float Radius;

    /// <summary>How far it pushes the top of a stiffness-1 plant at its center (meters). Default 0.6.</summary>
    [Unit(FieldUnit.Meters)]
    public float Strength;

    /// <summary>The defaults: a 1 m reach pushing 0.6 m.</summary>
    public FoliageInteractor()
    {
        Radius = 1f;
        Strength = 0.6f;
    }
}

/// <summary>
/// A circle on XZ around the entity's position where foliage isn't placed: paths, buildings, a campfire. It
/// may move. At most <see cref="FoliageSettings.MaxExclusions"/> count.
/// </summary>
public struct FoliageExclusion : IComponent
{
    /// <summary>The radius (meters). Default 2.</summary>
    [Range(0), Unit(FieldUnit.Meters)]
    public float Radius;

    /// <summary>The layers it clears: bit <see cref="FoliageLayer.ExclusionGroup"/> of each. All by default.</summary>
    public uint Mask;

    /// <summary>A 2 m circle clearing every layer.</summary>
    public FoliageExclusion()
    {
        Radius = 2f;
        Mask = uint.MaxValue;
    }

    /// <summary>A circle of <paramref name="radius"/> meters clearing every layer.</summary>
    public FoliageExclusion(float radius) : this() => Radius = radius;
}

/// <summary>
/// A density map for <see cref="FoliageLayer.DensityMap"/>: a grid of values 0..1 stretched over a world XZ
/// rectangle, sampled bilinearly between texel centers (0 outside). Fill it with <see cref="Set"/>; changes reach the
/// placement in the next frame (the CPU path re-places the tiles, the GPU path uploads the map once). Main thread only.
/// </summary>
public sealed class FoliageDensityMap
{
    private readonly float[] _values;

    /// <summary>A map of <paramref name="width"/>×<paramref name="depth"/> texels (at least 2 each) over the rectangle from <paramref name="min"/> of <paramref name="size"/> meters, all 1.</summary>
    /// <exception cref="ArgumentOutOfRangeException">A side below 2 or above 8192, or a size that isn't positive.</exception>
    public FoliageDensityMap(int width, int depth, Vector2 min, Vector2 size)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 2);
        ArgumentOutOfRangeException.ThrowIfLessThan(depth, 2);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(width, 8192);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(depth, 8192);
        if (!(size.X > 0) || !(size.Y > 0)) throw new ArgumentOutOfRangeException(nameof(size), "The map's size must be positive.");
        Width = width;
        Depth = depth;
        Min = min;
        Size = size;
        _values = new float[width * depth];
        Array.Fill(_values, 1f);
    }

    /// <summary>Texels along X.</summary>
    public int Width { get; }

    /// <summary>Texels along Z.</summary>
    public int Depth { get; }

    /// <summary>The world XZ corner.</summary>
    public Vector2 Min { get; }

    /// <summary>The world size (meters).</summary>
    public Vector2 Size { get; }

    /// <summary>Increases at every change.</summary>
    public int Revision { get; private set; }

    /// <summary>The values, row by row (Z), for bulk reads.</summary>
    public ReadOnlySpan<float> Values => _values;

    /// <summary>The value at texel (<paramref name="x"/>, <paramref name="z"/>).</summary>
    public float Get(int x, int z) => _values[Index(x, z)];

    /// <summary>Sets texel (<paramref name="x"/>, <paramref name="z"/>) to <paramref name="value"/>, clamped to 0..1.</summary>
    public void Set(int x, int z, float value)
    {
        _values[Index(x, z)] = Math.Clamp(float.IsFinite(value) ? value : 0f, 0f, 1f);
        Revision++;
    }

    /// <summary>Sets every texel from <paramref name="value"/>(x, z), clamped to 0..1.</summary>
    public void Fill(Func<int, int, float> value)
    {
        ArgumentNullException.ThrowIfNull(value);
        for (var z = 0; z < Depth; z++)
            for (var x = 0; x < Width; x++)
            {
                var v = value(x, z);
                _values[z * Width + x] = Math.Clamp(float.IsFinite(v) ? v : 0f, 0f, 1f);
            }
        Revision++;
    }

    /// <summary>The density at world point <paramref name="xz"/>: bilinear between texel centers, clamped at the edges, 0 outside the rectangle.</summary>
    public float Sample(Vector2 xz)
    {
        var uv = (xz - Min) / Size;
        if (uv.X < 0 || uv.Y < 0 || uv.X > 1 || uv.Y > 1) return 0f;
        var gx = Math.Clamp(uv.X * Width - 0.5f, 0f, Width - 1);
        var gz = Math.Clamp(uv.Y * Depth - 0.5f, 0f, Depth - 1);
        var ix = Math.Max(Math.Min((int)gx, Width - 2), 0);
        var iz = Math.Max(Math.Min((int)gz, Depth - 2), 0);
        float fx = gx - ix, fz = gz - iz;
        var jx = Math.Min(ix + 1, Width - 1);
        var jz = Math.Min(iz + 1, Depth - 1);
        var a = _values[iz * Width + ix];
        var b = _values[iz * Width + jx];
        var c = _values[jz * Width + ix];
        var d = _values[jz * Width + jx];
        var top = a + (b - a) * fx;
        var bottom = c + (d - c) * fx;
        return top + (bottom - top) * fz;
    }

    private int Index(int x, int z)
    {
        if ((uint)x >= (uint)Width || (uint)z >= (uint)Depth) throw new ArgumentOutOfRangeException(nameof(x), $"Texel ({x}, {z}) is outside the {Width}×{Depth} map.");
        return z * Width + x;
    }
}

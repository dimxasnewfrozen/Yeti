using System.Numerics;

namespace Yeti.Navigation;

/// <summary>
/// Navmesh area ids. Every navmesh polygon has one area (0..63), which a <see cref="NavQueryFilter"/> prices with a
/// cost and which decides the polygon's flags (<see cref="NavMeshSettings.SetAreaFlags"/>). Areas 1..62 are the game's
/// to name (water, road, door, ...); mark them with <see cref="NavGeometry.AddAreaBox"/> or
/// <see cref="NavGeometry.AddAreaVolume"/>.
/// </summary>
public static class NavArea
{
    /// <summary>Not walkable. Marking a volume with it carves the navmesh there.</summary>
    public const byte NotWalkable = 0;

    /// <summary>The area walkable geometry gets by default.</summary>
    public const byte Walkable = 63;

    /// <summary>The number of area ids (0..63).</summary>
    public const int Count = 64;
}

/// <summary>The outcome of a path query.</summary>
public enum NavPathStatus
{
    /// <summary>No path: the start or end isn't on (or near) the navmesh or grid, or there is no navmesh yet.</summary>
    Failed,

    /// <summary>The path reaches the end.</summary>
    Complete,

    /// <summary>
    /// The end can't be reached; the path leads to the reachable point closest to it. Also returned when the corner
    /// buffer was too small, in which case it holds the corners nearest the start.
    /// </summary>
    Partial,
}

/// <summary>How Recast splits the walkable surface into regions while baking (see Recast's documentation).</summary>
public enum NavPartition
{
    /// <summary>The nicest polygons, slowest to bake. Good for precomputed navmeshes with large open areas.</summary>
    Watershed,

    /// <summary>The fastest bake; long thin polygons that can make paths detour slightly.</summary>
    Monotone,

    /// <summary>Fast, and no watershed corner cases. Good for tiled meshes with small tiles.</summary>
    Layers,
}

/// <summary>A hit from <see cref="NavMesh3D.Raycast"/>: where a walk along the navmesh surface met a wall.</summary>
public struct NavRaycastHit
{
    /// <summary>Where the walk stopped, on the navmesh surface (the end position if nothing was hit).</summary>
    public Vector3 Point;

    /// <summary>The wall's horizontal normal (zero when nothing was hit).</summary>
    public Vector3 Normal;

    /// <summary>How far along the segment the hit is, 0..1 (1 when nothing was hit).</summary>
    public float Fraction;

    /// <summary>The horizontal distance from the start to <see cref="Point"/>, in meters.</summary>
    public float Distance;
}

/// <summary>
/// Which navmesh polygons a query may use and what each area costs. Create one per kind of agent or query and reuse it:
/// it is a class so queries stay allocation-free. <c>null</c> in a query means the default (every polygon with a
/// flag, every area costs 1).
/// </summary>
/// <remarks>
/// A polygon passes when it has at least one of <see cref="IncludeFlags"/> and none of <see cref="ExcludeFlags"/>
/// (a polygon with no flags never passes). The cost of crossing a polygon is its length times its area's cost; keep
/// costs at 1 or more, or A* may return longer paths than needed. Not thread-safe; change it between queries.
/// </remarks>
public sealed class NavQueryFilter
{
    private readonly float[] _areaCosts = new float[NavArea.Count];

    /// <summary>Creates a filter that includes every flag and prices every area at 1.</summary>
    public NavQueryFilter() => Array.Fill(_areaCosts, 1f);

    /// <summary>Polygons need at least one of these flags. All (0xFFFF) by default.</summary>
    public ushort IncludeFlags { get; set; } = 0xFFFF;

    /// <summary>Polygons with any of these flags are skipped. None by default.</summary>
    public ushort ExcludeFlags { get; set; }

    /// <summary>Sets the cost multiplier of an area (1 by default).</summary>
    /// <exception cref="ArgumentOutOfRangeException">The area is 64 or more, or the cost isn't finite and positive.</exception>
    public void SetAreaCost(byte area, float cost)
    {
        if (area >= NavArea.Count) throw new ArgumentOutOfRangeException(nameof(area), "Areas are 0..63.");
        if (!(cost > 0) || !float.IsFinite(cost)) throw new ArgumentOutOfRangeException(nameof(cost), "Area costs must be finite and positive.");
        _areaCosts[area] = cost;
    }

    /// <summary>The cost multiplier of an area.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The area is 64 or more.</exception>
    public float GetAreaCost(byte area) =>
        area < NavArea.Count ? _areaCosts[area] : throw new ArgumentOutOfRangeException(nameof(area), "Areas are 0..63.");

    internal float[] AreaCosts => _areaCosts;
}

/// <summary>
/// Bake settings for a <see cref="NavMesh3D"/>: the agent the navmesh is for and how finely to sample the level. Units
/// are meters and degrees, +Y up (like Yeti.Physics3D).
/// </summary>
/// <remarks>
/// A navmesh fits one agent size. For several sizes, bake several <see cref="NavMeshData"/> and query each through its
/// own <see cref="NavMesh3D"/>. Smaller cells are more accurate and slower to bake: keep <see cref="CellSize"/> about a
/// half to a third of <see cref="AgentRadius"/>, and <see cref="CellHeight"/> about half of <see cref="CellSize"/>.
/// </remarks>
public sealed class NavMeshSettings
{
    private ushort[] _areaFlags = CreateAreaFlags();

    /// <summary>How far the navmesh stays from walls, in meters. Defaults to 0.5.</summary>
    [Range(0), Unit(FieldUnit.Meters), Step(0.05)]
    public float AgentRadius { get; set; } = 0.5f;

    /// <summary>The headroom an agent needs, in meters. Defaults to 2.</summary>
    [Range(0), Unit(FieldUnit.Meters), Step(0.05)]
    public float AgentHeight { get; set; } = 2f;

    /// <summary>The highest step an agent walks up or down, in meters. Defaults to 0.4.</summary>
    [Range(0), Unit(FieldUnit.Meters), Step(0.05)]
    public float AgentMaxClimb { get; set; } = 0.4f;

    /// <summary>The steepest walkable slope, in degrees (0..90). Defaults to 45.</summary>
    [Range(0, 90), Unit(FieldUnit.Degrees)]
    public float AgentMaxSlope { get; set; } = 45f;

    /// <summary>The horizontal voxel size, in meters. Defaults to 0.25.</summary>
    [Header("Bake"), Range(0.001), Unit(FieldUnit.Meters), Step(0.01)]
    public float CellSize { get; set; } = 0.25f;

    /// <summary>The vertical voxel size, in meters. Defaults to 0.1.</summary>
    [Range(0.001), Unit(FieldUnit.Meters), Step(0.01)]
    public float CellHeight { get; set; } = 0.1f;

    /// <summary>
    /// The side of a navmesh tile, in cells (16..1024). Tiles bake in parallel, and dynamic obstacles rebuild only the
    /// tiles they touch. Defaults to 64 (16 m with the default cell size).
    /// </summary>
    [Range(16, 1024)]
    public int TileSize { get; set; } = 64;

    /// <summary>
    /// The most tiles a navmesh may have (bounds / tile size, rounded up, per axis, multiplied). Larger levels fail to
    /// bake with a message. Defaults to 65,536.
    /// </summary>
    [Range(1)]
    public int MaxTiles { get; set; } = 1 << 16;

    /// <summary>Regions smaller than this (cells per side) are removed. Defaults to 8.</summary>
    [Range(0)]
    public int RegionMinSize { get; set; } = 8;

    /// <summary>Regions smaller than this (cells per side) merge into neighbours. Defaults to 20.</summary>
    [Range(0)]
    public int RegionMergeSize { get; set; } = 20;

    /// <summary>The longest polygon edge along walls, in meters (0 for no limit). Defaults to 12.</summary>
    [Range(0), Unit(FieldUnit.Meters)]
    public float EdgeMaxLength { get; set; } = 12f;

    /// <summary>How far simplified wall edges may stray from the voxel outline, in cells. Defaults to 1.3.</summary>
    public float EdgeMaxError { get; set; } = 1.3f;

    /// <summary>The most vertices per navmesh polygon (3..6). Defaults to 6.</summary>
    [Range(3, 6)]
    public int VertsPerPoly { get; set; } = 6;

    /// <summary>The height-detail sampling distance, in cells (below 0.9 turns detail sampling off). Defaults to 6.</summary>
    public float DetailSampleDistance { get; set; } = 6f;

    /// <summary>How far the height detail may stray from the surface, in cell heights. Defaults to 1.</summary>
    public float DetailSampleMaxError { get; set; } = 1f;

    /// <summary>How the walkable surface is split into regions. Defaults to <see cref="NavPartition.Watershed"/>.</summary>
    public NavPartition Partition { get; set; } = NavPartition.Watershed;

    /// <summary>Lets agents step up onto low obstacles (up to <see cref="AgentMaxClimb"/>). Defaults to true.</summary>
    public bool FilterLowHangingObstacles { get; set; } = true;

    /// <summary>Removes walkable spans at ledges higher than <see cref="AgentMaxClimb"/>. Defaults to true.</summary>
    public bool FilterLedgeSpans { get; set; } = true;

    /// <summary>Removes walkable spans with less than <see cref="AgentHeight"/> of headroom. Defaults to true.</summary>
    public bool FilterWalkableLowHeightSpans { get; set; } = true;

    /// <summary>
    /// Sets the polygon flags polygons of <paramref name="area"/> get when baked (1 for every area by default), which
    /// <see cref="NavQueryFilter.IncludeFlags"/> and <see cref="NavQueryFilter.ExcludeFlags"/> test.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The area is 64 or more.</exception>
    public void SetAreaFlags(byte area, ushort flags)
    {
        if (area >= NavArea.Count) throw new ArgumentOutOfRangeException(nameof(area), "Areas are 0..63.");
        _areaFlags[area] = flags;
    }

    /// <summary>The polygon flags polygons of <paramref name="area"/> get when baked.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The area is 64 or more.</exception>
    public ushort GetAreaFlags(byte area) =>
        area < NavArea.Count ? _areaFlags[area] : throw new ArgumentOutOfRangeException(nameof(area), "Areas are 0..63.");

    /// <summary>A copy of these settings.</summary>
    public NavMeshSettings Copy()
    {
        var c = (NavMeshSettings)MemberwiseClone();
        c._areaFlags = (ushort[])_areaFlags.Clone();
        return c;
    }

    internal ushort[] AreaFlags => _areaFlags;

    /// <summary>Throws if a setting is out of its documented range.</summary>
    /// <exception cref="ArgumentOutOfRangeException">A setting is out of range.</exception>
    public void Validate()
    {
        static bool Pos(float v) => v > 0 && float.IsFinite(v);
        static bool NonNeg(float v) => v >= 0 && float.IsFinite(v);
        if (!Pos(CellSize) || !Pos(CellHeight)) throw new ArgumentOutOfRangeException(nameof(CellSize), "CellSize and CellHeight must be positive.");
        if (!NonNeg(AgentRadius) || !Pos(AgentHeight) || !NonNeg(AgentMaxClimb))
            throw new ArgumentOutOfRangeException(nameof(AgentRadius), "AgentRadius and AgentMaxClimb must be non-negative and AgentHeight positive.");
        if (!(AgentMaxSlope >= 0 && AgentMaxSlope <= 90)) throw new ArgumentOutOfRangeException(nameof(AgentMaxSlope), "AgentMaxSlope must be 0..90 degrees.");
        if (TileSize < 16 || TileSize > 1024) throw new ArgumentOutOfRangeException(nameof(TileSize), "TileSize must be 16..1024 cells.");
        if (MaxTiles < 1 || MaxTiles > 1 << 22) throw new ArgumentOutOfRangeException(nameof(MaxTiles), "MaxTiles must be 1..4,194,304.");
        if (RegionMinSize < 0 || RegionMergeSize < 0) throw new ArgumentOutOfRangeException(nameof(RegionMinSize), "Region sizes must be non-negative.");
        if (!NonNeg(EdgeMaxLength) || !NonNeg(EdgeMaxError)) throw new ArgumentOutOfRangeException(nameof(EdgeMaxLength), "Edge settings must be non-negative.");
        if (VertsPerPoly < 3 || VertsPerPoly > 6) throw new ArgumentOutOfRangeException(nameof(VertsPerPoly), "VertsPerPoly must be 3..6.");
        if (!NonNeg(DetailSampleDistance) || !NonNeg(DetailSampleMaxError))
            throw new ArgumentOutOfRangeException(nameof(DetailSampleDistance), "Detail settings must be non-negative.");
    }

    private static ushort[] CreateAreaFlags()
    {
        var flags = new ushort[NavArea.Count];
        Array.Fill(flags, (ushort)1);
        flags[NavArea.NotWalkable] = 0;
        return flags;
    }
}

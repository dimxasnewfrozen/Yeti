using System.Numerics;
using Yeti.Assets;
using Yeti.Tilemaps;
using Yeti.Transforms;

namespace Yeti.Navigation;

/// <summary>Settings for <see cref="NavigationPlugin"/>. Every value has a documented default.</summary>
public sealed class NavigationConfig
{
    /// <summary>Bake settings for <see cref="NavMesh3D.BakeAsync()"/> (agent size, cell size, tiles). Defaults to <c>new NavMeshSettings()</c>.</summary>
    public NavMeshSettings NavMesh { get; set; } = new();

    /// <summary>Half the size of the box navmesh queries snap positions within, in meters. Defaults to (2, 4, 2).</summary>
    [Range(0), Unit(FieldUnit.Meters)]
    public Vector3 QueryExtents { get; set; } = new(2, 4, 2);

    /// <summary>The most navmesh polygons a path may cross (the search's corridor buffer). Defaults to 512.</summary>
    [Range(1)]
    public int MaxPathPolygons { get; set; } = 512;

    /// <summary>How far a <see cref="NavObstacle"/> moves before its tiles are rebuilt, in meters. Defaults to 0.1.</summary>
    [Range(0), Unit(FieldUnit.Meters), Step(0.05)]
    public float ObstacleMoveThreshold { get; set; } = 0.1f;

    /// <summary>The most agent paths planned per fixed step; the rest wait their turn. Defaults to 16.</summary>
    [Range(1)]
    public int MaxPathRequestsPerStep { get; set; } = 16;

    /// <summary>Seconds between re-plans of a moving agent's path (0 turns periodic re-planning off). Defaults to 1.</summary>
    [Range(0), Unit(FieldUnit.Seconds)]
    public float RepathInterval { get; set; } = 1f;

    /// <summary>The most corners an agent's path holds; longer paths are re-planned as the agent goes. Defaults to 32.</summary>
    [Range(2)]
    public int MaxCorners { get; set; } = 32;

    /// <summary>How many neighbours each agent avoids at most: the nearest ones within range. Defaults to 6.</summary>
    [Header("Avoidance"), Range(0, SoftMax = 16)]
    public int AvoidanceMaxNeighbours { get; set; } = 6;

    /// <summary>Neighbours within this many of the agent's radii are avoided. Defaults to 12.</summary>
    [Range(0)]
    public float AvoidanceRangeScale { get; set; } = 12f;

    /// <summary>How far ahead avoidance looks for collisions, in seconds. Defaults to 2.5.</summary>
    [Range(0.01), Unit(FieldUnit.Seconds)]
    public float AvoidanceTimeHorizon { get; set; } = 2.5f;

    /// <summary>
    /// Where the agent system runs in <see cref="Phase.FixedUpdate"/>. Defaults to <c>SystemOrder.BeforePhysics - 100</c>,
    /// so movers at <see cref="SystemOrder.BeforePhysics"/> read this step's <see cref="NavAgent.DesiredVelocity"/>.
    /// </summary>
    [Header("Systems")]
    public int AgentSystemOrder { get; set; } = SystemOrder.BeforePhysics - 100;

    /// <summary>
    /// Whether <see cref="NavigationPlugin"/> adds a <see cref="TerrainNavGeometrySource"/> to <see cref="NavMesh3D.Sources"/>,
    /// so bakes include every <c>Terrain</c>. Defaults to true; false to leave terrains out or add your own source.
    /// </summary>
    public bool IncludeTerrain { get; set; } = true;

    /// <summary>Whether the agent system is added. Defaults to true; false to steer agents with your own system.</summary>
    public bool AddAgentSystem { get; set; } = true;

    internal NavigationConfig Copy()
    {
        var c = (NavigationConfig)MemberwiseClone();
        c.NavMesh = NavMesh.Copy();
        return c;
    }

    internal void Validate()
    {
        NavMesh.Validate();
        if (!(QueryExtents.X >= 0 && QueryExtents.Y >= 0 && QueryExtents.Z >= 0) || !NavGeometry.IsFinite(QueryExtents))
            throw new ArgumentOutOfRangeException(nameof(QueryExtents), "QueryExtents must be finite and non-negative.");
        if (MaxPathPolygons < 1) throw new ArgumentOutOfRangeException(nameof(MaxPathPolygons), "MaxPathPolygons must be at least 1.");
        if (MaxPathRequestsPerStep < 1) throw new ArgumentOutOfRangeException(nameof(MaxPathRequestsPerStep), "MaxPathRequestsPerStep must be at least 1.");
        if (MaxCorners < 2) throw new ArgumentOutOfRangeException(nameof(MaxCorners), "MaxCorners must be at least 2.");
        if (AvoidanceMaxNeighbours < 0) throw new ArgumentOutOfRangeException(nameof(AvoidanceMaxNeighbours), "AvoidanceMaxNeighbours must be non-negative.");
        if (!(RepathInterval >= 0) || !(ObstacleMoveThreshold >= 0) || !(AvoidanceRangeScale >= 0) || !(AvoidanceTimeHorizon > 0))
            throw new ArgumentOutOfRangeException(nameof(RepathInterval), "RepathInterval, ObstacleMoveThreshold and AvoidanceRangeScale must be non-negative, AvoidanceTimeHorizon positive.");
    }
}

/// <summary>
/// Adds navigation: the <see cref="NavMesh3D"/>, <see cref="NavGrid2D"/> and <see cref="NavAgents"/> resources, the
/// <c>.navmesh</c> asset loader, and the systems that apply finished bakes and steer <see cref="NavAgent"/>s.
/// Headless; runs on servers.
/// </summary>
/// <remarks>
/// <para>
/// <b>Systems:</b> in <see cref="Phase.First"/> (engine order) the navmesh applies finished bakes, tile rebuilds and
/// asset loads, carves <see cref="NavObstacle"/>s, and a <see cref="NavGridSource2D"/> map rebuilds the grid. In
/// <see cref="Phase.FixedUpdate"/> at <see cref="NavigationConfig.AgentSystemOrder"/> agents plan and steer.
/// </para>
/// <para>
/// Nothing is baked automatically: call <see cref="NavMesh3D.BakeAsync()"/>, or <see cref="NavMesh3D.Use"/> a baked
/// <c>.navmesh</c>. Add <c>Yeti.Navigation.Physics3D</c>'s plugin to bake from static colliders.
/// </para>
/// </remarks>
public sealed class NavigationPlugin : IPlugin
{
    private readonly NavigationConfig? _config; // null: the project's

    /// <summary>Creates the plugin with the project's settings (<see cref="ProjectPackages"/>), else the defaults.</summary>
    public NavigationPlugin() : this(null) { }

    /// <summary>Creates the plugin.</summary>
    /// <param name="config">Settings; null for the project's, else the defaults.</param>
    /// <exception cref="ArgumentOutOfRangeException">A setting is out of its documented range.</exception>
    public NavigationPlugin(NavigationConfig? config)
    {
        _config = config?.Copy();
        _config?.Validate();
    }

    /// <inheritdoc />
    public void Build(App app)
    {
        if (app.Resources.Contains<NavMesh3D>())
            throw new InvalidOperationException("NavigationPlugin was already added.");
        var config = ProjectPackages.Settings(app, _config, static () => new NavigationConfig());
        config.Validate();
        var mesh = app.Resources.Insert(new NavMesh3D(config, app.World));
        var grid = app.Resources.Insert(new NavGrid2D());
        var agents = app.Resources.Insert(new NavAgents(config));
        if (app.Resources.TryGet<AssetServer>(out var assets) && !assets.HasLoader<NavMeshData>())
            assets.Register(new NavMeshDataLoader());
        if (config.IncludeTerrain && app.Resources.TryGet<AssetServer>(out var terrainAssets))
            mesh.Sources.Add(new TerrainNavGeometrySource(terrainAssets));
        app.AddSystem(Phase.First, new NavMeshUpdateSystem(mesh, grid, app.Resources), SystemOrder.Engine + 300);
        if (config.AddAgentSystem)
            app.AddSystem(Phase.FixedUpdate, new NavAgentSystem(agents, mesh, grid, config), config.AgentSystemOrder);
    }
}

/// <summary>Applies background navmesh work and keeps a tile-map grid source in sync, once per frame.</summary>
internal sealed class NavMeshUpdateSystem(NavMesh3D mesh, NavGrid2D grid, Resources resources) : GameSystem
{
    private Query<NavGridSource2D, TileMap2D>? _sources;
    private DataAssets? _dataAssets;
    private Entity _source;
    private TileMapLayer[] _layers = [];
    private int[] _versions = [];
    private TileSet? _set;
    private int _setRevision;
    private Vector2 _position;
    private Vector2 _cell;

    protected override void OnAttach() => _sources = World.Query<NavGridSource2D, TileMap2D>();

    protected override void OnUpdate()
    {
        mesh.Update();
        SyncGrid();
    }

    private void SyncGrid()
    {
        foreach (var chunk in _sources!.Chunks)
        {
            var src = chunk.Span1;
            var maps = chunk.Span2;
            var entities = chunk.Entities;
            for (var i = 0; i < src.Length; i++)
            {
                if (!src[i].Enabled) continue;
                Sync(entities[i], in maps[i]);
                return;
            }
        }
    }

    private void Sync(Entity e, in TileMap2D map)
    {
        _dataAssets ??= resources.TryGet<DataAssets>(out var d) ? d : null;
        TileSet? set = null;
        if (_dataAssets != null && map.TileSet.IsValid) _dataAssets.TryGet(map.TileSet, out set);
        map.TryGetCellSize(set, out var cell);
        var pos = e.Has<Transform2D>() ? e.Get<Transform2D>().Position : Vector2.Zero;
        var layers = map.Layers ?? [];
        var changed = e != _source || set != _set || (set != null && set.Revision != _setRevision) || pos != _position || cell != _cell
                      || layers.Length != _layers.Length;
        for (var i = 0; !changed && i < layers.Length; i++)
            changed = !ReferenceEquals(layers[i].Tiles, _layers[i].Tiles) || layers[i].Collision != _layers[i].Collision
                      || layers[i].Offset != _layers[i].Offset || (layers[i].Tiles?.Version ?? 0) != _versions[i];
        if (!changed) return;
        _source = e;
        _set = set;
        _setRevision = set?.Revision ?? 0;
        _position = pos;
        _cell = cell;
        if (_layers.Length != layers.Length)
        {
            _layers = new TileMapLayer[layers.Length];
            _versions = new int[layers.Length];
        }
        for (var i = 0; i < layers.Length; i++)
        {
            _layers[i] = layers[i];
            _versions[i] = layers[i].Tiles?.Version ?? 0;
        }
        grid.BuildFromTileMap(map, set, pos);
    }
}

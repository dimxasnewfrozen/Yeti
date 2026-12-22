using System.Numerics;
using System.Reflection;
using Yeti.Assets;

namespace Yeti.Editor;

/// <summary>The editor's copy of a <c>Yeti.Navigation.NavDebugTriangle</c>.</summary>
internal struct NavTriangleView
{
    public Vector3 A, B, C;
    public byte Area;
}

/// <summary>The editor's copy of a <c>Yeti.Navigation.NavDebugEdge</c>.</summary>
internal struct NavEdgeView
{
    public Vector3 A, B;
    public bool IsBoundary;
}

/// <summary>The editor's copy of a <c>Yeti.Navigation.NavOffMeshLink</c>.</summary>
internal struct NavLinkView
{
    public Vector3 Start, End;
    public float Radius;
    public bool Bidirectional;
}

/// <summary>The editor's copy of a <c>Yeti.Navigation.NavAgentDebugInfo</c>.</summary>
internal struct NavAgentView
{
    public Entity Entity;
    public bool Is3D;
    public Vector3 Position;
    public float Radius;
    public Vector3 DesiredVelocity, SteeringTarget;
}

/// <summary>The navmesh bake settings the Navigation panel edits (a subset of <c>NavMeshSettings</c>).</summary>
internal struct NavBakeSettings
{
    public float AgentRadius, AgentHeight, AgentMaxClimb, AgentMaxSlope, CellSize;
}

/// <summary>A list a navigation resource fills (<c>GetDebugTriangles(List&lt;T&gt;)</c> and the like), read as editor views.</summary>
internal abstract class NavListReader<TView> where TView : struct
{
    public abstract int Fill();
    public abstract TView this[int index] { get; }

    public static NavListReader<TView> Bind(object instance, string method, Type itemType) =>
        (NavListReader<TView>)Activator.CreateInstance(typeof(NavListReader<,>).MakeGenericType(itemType, typeof(TView)), instance, method)!;
}

/// <summary>Reads a list of navigation items through a method found by name, and copies them into the editor's own type.</summary>
internal sealed class NavListReader<TItem, TView> : NavListReader<TView> where TView : struct
{
    private readonly List<TItem> _list = [];
    private readonly Func<List<TItem>, int> _fill;
    private readonly Func<TItem, TView> _copy = OptionalTypes.Copier<TItem, TView>();

    public NavListReader(object instance, string method)
    {
        var m = instance.GetType().GetMethod(method, [typeof(List<TItem>)]) ?? throw new MissingMethodException(instance.GetType().Name, method);
        _fill = (Func<List<TItem>, int>)Delegate.CreateDelegate(typeof(Func<List<TItem>, int>), instance, m);
    }

    public override int Fill() => _fill(_list);

    public override TView this[int index] => _copy(_list[index]);
}

/// <summary>
/// The editor's link to <c>Yeti.Navigation</c>, found at run time by type name: the app's <c>NavMesh3D</c>,
/// <c>NavAgents</c> and <c>NavGrid2D</c> resources, with the reads the debug view needs bound once (no reflection per
/// frame), and the one-off actions (bake, load, sample, set a destination) through reflection.
/// </summary>
internal sealed class NavBridge
{
    /// <summary><c>GetPath</c> of a navigation world, bound to an instance.</summary>
    private delegate int PathGetter(Entity agent, Span<Vector3> corners);

    private readonly Func<int> _meshVersion, _gridVersion, _gridWidth, _gridHeight;
    private readonly Func<bool> _isReady;
    private readonly Func<Vector2> _cellSize, _origin;
    private readonly Func<int, int, byte> _cost;
    private readonly PathGetter _path;
    private readonly Type _agentType, _dataType, _assetType;

    private NavBridge(Type meshType, object mesh, object agents, object grid, Type agentType, Type dataType, Type assetType,
        Type triangle, Type edge, Type link, Type agentInfo)
    {
        Mesh = mesh;
        _agentType = agentType;
        _dataType = dataType;
        _assetType = assetType;
        _meshVersion = Getter<int>(mesh, "Version");
        _isReady = Getter<bool>(mesh, "IsReady");
        _gridVersion = Getter<int>(grid, "Version");
        _gridWidth = Getter<int>(grid, "Width");
        _gridHeight = Getter<int>(grid, "Height");
        _cellSize = Getter<Vector2>(grid, "CellSize");
        _origin = Getter<Vector2>(grid, "Origin");
        _cost = (Func<int, int, byte>)Delegate.CreateDelegate(typeof(Func<int, int, byte>), grid, grid.GetType().GetMethod("GetCost", [typeof(int), typeof(int)])!);
        _path = (PathGetter)Delegate.CreateDelegate(typeof(PathGetter), agents, agents.GetType().GetMethod("GetPath", [typeof(Entity), typeof(Span<Vector3>)])!);
        Triangles = NavListReader<NavTriangleView>.Bind(mesh, "GetDebugTriangles", triangle);
        Edges = NavListReader<NavEdgeView>.Bind(mesh, "GetDebugEdges", edge);
        Links = NavListReader<NavLinkView>.Bind(mesh, "GetDebugOffMeshLinks", link);
        Agents = NavListReader<NavAgentView>.Bind(agents, "GetDebugAgents", agentInfo);
        _ = meshType;
    }

    private static Func<T> Getter<T>(object instance, string property) =>
        (Func<T>)Delegate.CreateDelegate(typeof(Func<T>), instance, instance.GetType().GetProperty(property)!.GetMethod!);

    /// <summary>Binds to the app's navigation resources, or null when <c>Yeti.Navigation</c> isn't loaded or its plugin wasn't added.</summary>
    public static NavBridge? TryCreate(Resources resources)
    {
        const string ns = "Yeti.Navigation.", asm = ", Yeti.Navigation";
        Type? T(string name) => OptionalTypes.Find(ns + name + asm);
        if (T("NavMesh3D") is not { } meshType || T("NavAgents") is not { } agentsType || T("NavGrid2D") is not { } gridType
            || T("NavAgent") is not { } agentType || T("NavMeshData") is not { } dataType || T("NavMeshAsset") is not { } assetType
            || T("NavDebugTriangle") is not { } tri || T("NavDebugEdge") is not { } edge || T("NavOffMeshLink") is not { } link
            || T("NavAgentDebugInfo") is not { } info) return null;
        if (OptionalTypes.Resource(resources, meshType) is not { } mesh || OptionalTypes.Resource(resources, agentsType) is not { } agents
            || OptionalTypes.Resource(resources, gridType) is not { } grid) return null;
        return new NavBridge(meshType, mesh, agents, grid, agentType, dataType, assetType, tri, edge, link, info);
    }

    /// <summary>The <c>NavMesh3D</c> resource.</summary>
    public object Mesh { get; }

    public int MeshVersion => _meshVersion();
    public bool IsReady => _isReady();
    public NavListReader<NavTriangleView> Triangles { get; }
    public NavListReader<NavEdgeView> Edges { get; }
    public NavListReader<NavLinkView> Links { get; }
    public NavListReader<NavAgentView> Agents { get; }

    /// <summary>An agent's path corners into <paramref name="corners"/>; returns how many.</summary>
    public int GetPath(Entity agent, Span<Vector3> corners) => _path(agent, corners);

    public int GridVersion => _gridVersion();
    public int GridWidth => _gridWidth();
    public int GridHeight => _gridHeight();
    public Vector2 GridCellSize => _cellSize();
    public Vector2 GridOrigin => _origin();
    public byte GridCost(int x, int y) => _cost(x, y);

    /// <summary>The number of geometry sources a bake collects from (0: nothing to bake, e.g. no physics bridge).</summary>
    public int SourceCount => Mesh.GetType().GetProperty("Sources")!.GetValue(Mesh) is System.Collections.ICollection c ? c.Count : 0;

    // ---------------------------------------------------------------- settings and bakes (one-off: reflection)

    private object Settings => Mesh.GetType().GetProperty("Settings")!.GetValue(Mesh)!;

    /// <summary>The navmesh's current bake settings.</summary>
    public NavBakeSettings GetSettings()
    {
        var s = Settings;
        float F(string name) => (float)s.GetType().GetProperty(name)!.GetValue(s)!;
        return new NavBakeSettings
        {
            AgentRadius = F(nameof(NavBakeSettings.AgentRadius)), AgentHeight = F(nameof(NavBakeSettings.AgentHeight)),
            AgentMaxClimb = F(nameof(NavBakeSettings.AgentMaxClimb)), AgentMaxSlope = F(nameof(NavBakeSettings.AgentMaxSlope)),
            CellSize = F(nameof(NavBakeSettings.CellSize)),
        };
    }

    /// <summary>Sets the navmesh's bake settings (the next <c>BakeAsync</c> copies them).</summary>
    public void SetSettings(in NavBakeSettings settings)
    {
        var s = Settings;
        void F(string name, float v) => s.GetType().GetProperty(name)!.SetValue(s, v);
        F(nameof(NavBakeSettings.AgentRadius), settings.AgentRadius);
        F(nameof(NavBakeSettings.AgentHeight), settings.AgentHeight);
        F(nameof(NavBakeSettings.AgentMaxClimb), settings.AgentMaxClimb);
        F(nameof(NavBakeSettings.AgentMaxSlope), settings.AgentMaxSlope);
        F(nameof(NavBakeSettings.CellSize), settings.CellSize);
    }

    /// <summary>Starts <c>NavMesh3D.BakeAsync()</c> (from the scene's geometry sources); returns the job.</summary>
    public NavBakeJobView BakeAsync()
    {
        var job = Mesh.GetType().GetMethod("BakeAsync", Type.EmptyTypes)!.Invoke(Mesh, null)!;
        return new NavBakeJobView(job);
    }

    /// <summary>Loads a <c>.navmesh</c> file to check it reads back; returns its polygon count.</summary>
    public int ReadPolygonCount(Stream stream)
    {
        var data = _dataType.GetMethod("Read", [typeof(Stream)])!.Invoke(null, [stream])!;
        return (int)_dataType.GetProperty("PolygonCount")!.GetValue(data)!;
    }

    /// <summary>Makes the navmesh follow the <c>.navmesh</c> asset at <paramref name="path"/> (relative to the asset root; hot-reloads).</summary>
    public void Use(AssetServer assets, string path)
    {
        var asset = _assetType.GetMethod("Load", [typeof(AssetServer), typeof(string)])!.Invoke(null, [assets, path])!;
        Mesh.GetType().GetMethod("Use")!.Invoke(Mesh, [asset, assets]);
    }

    /// <summary>The nearest navmesh point within <paramref name="maxDistance"/> (per axis), as <c>SamplePosition</c>.</summary>
    public bool SamplePosition(Vector3 position, float maxDistance, out Vector3 result)
    {
        var method = Mesh.GetType().GetMethod("SamplePosition")!;
        var args = new object?[] { position, maxDistance, null, null };
        var ok = (bool)method.Invoke(Mesh, args)!;
        result = ok ? (Vector3)args[2]! : default;
        return ok;
    }

    /// <summary>Whether <paramref name="entity"/> has a <c>NavAgent</c>.</summary>
    public bool IsAgent(Entity entity) => ComponentInfo.For(_agentType) is { } info && entity.IsAlive && info.Has(entity);

    /// <summary>Calls <c>NavAgent.SetDestination</c> on the entity's agent (no undo: a Play-time tool).</summary>
    public bool SetDestination(Entity entity, Vector3 destination)
    {
        if (ComponentInfo.For(_agentType) is not { Get: not null, Set: not null } info || !entity.IsAlive || !info.Has(entity)) return false;
        var box = info.Get(entity);
        _agentType.GetMethod("SetDestination", [typeof(Vector3)])!.Invoke(box, [destination]);
        info.Set(entity, box);
        return true;
    }
}

/// <summary>A running or finished <c>NavBakeJob</c>, read through reflection (polled once per frame while it runs).</summary>
internal sealed class NavBakeJobView(object job)
{
    private readonly PropertyInfo _data = job.GetType().GetProperty("Data")!;
    private readonly PropertyInfo _error = job.GetType().GetProperty("Error")!;

    /// <summary>The bake as a task (its result is the <c>NavMeshData</c>).</summary>
    public Task Task { get; } = (Task)job.GetType().GetProperty("Task")!.GetValue(job)!;

    public bool IsCompleted => Task.IsCompleted;
    public bool Succeeded => Task.IsCompletedSuccessfully;

    /// <summary>Why it failed (null while running, on success, or when cancelled).</summary>
    public string? Error => (string?)_error.GetValue(job);

    /// <summary>The baked <c>NavMeshData</c>, once it succeeded.</summary>
    public object? Data => _data.GetValue(job);

    /// <summary>Stops the bake.</summary>
    public void Cancel() => job.GetType().GetMethod("Cancel")!.Invoke(job, null);

    /// <summary>Writes the baked data in the <c>.navmesh</c> format (<c>NavMeshData.Save</c>, with its source geometry).</summary>
    public void Save(Stream stream)
    {
        var data = Data ?? throw new InvalidOperationException("The bake has no result.");
        data.GetType().GetMethod("Save", [typeof(Stream), typeof(bool)])!.Invoke(data, [stream, true]);
    }

    /// <summary>The baked polygon and tile counts.</summary>
    public (int Polygons, int Tiles) Counts()
    {
        var data = Data;
        if (data == null) return (0, 0);
        return ((int)data.GetType().GetProperty("PolygonCount")!.GetValue(data)!, (int)data.GetType().GetProperty("TileCount")!.GetValue(data)!);
    }
}

using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Yeti.Assets;
using Yeti.Scenes;
using Yeti.Transforms;

namespace Yeti.Streaming;

/// <summary>Which world plane a <see cref="StreamingWorld"/>'s grid lies in.</summary>
public enum StreamingPlane
{
    /// <summary>The ground plane of a 3D world (y up): cell X runs along world X, cell Y along world Z.</summary>
    XZ,

    /// <summary>A 2D world: cell X runs along world X, cell Y along world Y.</summary>
    XY,
}

/// <summary>A grid cell's coordinates in a <see cref="StreamingWorld"/>.</summary>
/// <param name="X">The column.</param>
/// <param name="Y">The row (along world Z on the <see cref="StreamingPlane.XZ"/> plane).</param>
public readonly record struct StreamingCell(int X, int Y);

/// <summary>
/// One streamed cell of a <see cref="StreamingWorld"/>: the grid cell and the scene that fills it. Plain data, listed in
/// <see cref="StreamingWorld.Chunks"/>.
/// </summary>
public struct StreamingChunk
{
    /// <summary>The cell's column.</summary>
    public int X;

    /// <summary>The cell's row.</summary>
    public int Y;

    /// <summary>The scene loaded (additively, through <see cref="SceneManager"/>) while the cell is in range.</summary>
    [AssetPath]
    public string Scene;

    /// <summary>
    /// Higher loads first and is unloaded last when <see cref="WorldStreamer.MaxLoadedCells"/> is reached. Cells of equal
    /// priority go nearest first. Defaults to 0.
    /// </summary>
    public int Priority;

    /// <summary>
    /// Moves the scene's top-level entities by the cell's origin (its minimum corner) when it loads, so one scene authored
    /// around (0, 0) can fill many cells. False (the default) keeps the positions the scene was saved with: author each
    /// cell scene in world coordinates.
    /// </summary>
    public bool PlaceAtCell;

    /// <summary>Creates a chunk.</summary>
    public StreamingChunk(int x, int y, string scene, int priority = 0, bool placeAtCell = false)
    {
        X = x;
        Y = y;
        Scene = scene;
        Priority = priority;
        PlaceAtCell = placeAtCell;
    }
}

/// <summary>
/// A streamed world: a grid of cells, each filled by a scene, plus the distances at which cells load and unload. A data
/// asset (<c>.data.json</c>), so it can be authored as a file and loaded with <see cref="DataAssets"/>; it can also be
/// built in code. Hand it to <see cref="WorldStreamer.Use"/>.
/// </summary>
/// <remarks>
/// <para>Cells come from two places, combined:</para>
/// <list type="bullet">
/// <item><see cref="Chunks"/>: an explicit list, one entry per cell, with its own priority.</item>
/// <item><see cref="Pattern"/>: a naming convention, such as <c>world/cell_{x}_{y}.scene.json</c>, expanded for every
/// cell from (<see cref="PatternMinX"/>, <see cref="PatternMinY"/>) to (<see cref="PatternMaxX"/>,
/// <see cref="PatternMaxY"/>). Cells whose file doesn't exist are skipped. A cell listed in <see cref="Chunks"/>
/// wins over the pattern.</item>
/// </list>
/// <para>Cell (x, y) covers <c>Origin + (x, y) * CellSize</c> to <c>Origin + (x + 1, y + 1) * CellSize</c> on the
/// <see cref="Plane"/>. Distances are measured on that plane from a <see cref="StreamingSource"/> to the nearest point of
/// the cell, so height doesn't count.</para>
/// </remarks>
[DataAsset, SceneName("yeti.streaming-world")]
public sealed class StreamingWorld
{
    /// <summary>The side of a square cell, in world units. Defaults to 64.</summary>
    public float CellSize = 64f;

    /// <summary>The plane the grid lies in. Defaults to <see cref="StreamingPlane.XZ"/> (3D ground).</summary>
    public StreamingPlane Plane = StreamingPlane.XZ;

    /// <summary>The world position of cell (0, 0)'s minimum corner, on the <see cref="Plane"/>. Defaults to (0, 0).</summary>
    public Vector2 Origin;

    /// <summary>A cell starts loading when a source comes this close to it (world units). Defaults to 96.</summary>
    public float LoadDistance = 96f;

    /// <summary>
    /// A loaded cell unloads once every source is farther than this. Keep it above <see cref="LoadDistance"/>: the gap
    /// (hysteresis) stops a cell from loading and unloading over and over as a player walks along its edge. Values below
    /// <see cref="LoadDistance"/> are treated as equal to it. Defaults to 128.
    /// </summary>
    public float UnloadDistance = 128f;

    /// <summary>The cells, listed one by one.</summary>
    public StreamingChunk[]? Chunks;

    /// <summary>
    /// A scene path with <c>{x}</c> and <c>{y}</c> placeholders, expanded for every cell in the pattern's range. Null or
    /// empty for none. A pattern with no placeholders fills every cell in the range with the same scene (use it with
    /// <see cref="PatternPlaceAtCell"/>).
    /// </summary>
    public string? Pattern;

    /// <summary>The first column the pattern covers.</summary>
    public int PatternMinX;

    /// <summary>The first row the pattern covers.</summary>
    public int PatternMinY;

    /// <summary>The last column the pattern covers (inclusive).</summary>
    public int PatternMaxX;

    /// <summary>The last row the pattern covers (inclusive).</summary>
    public int PatternMaxY;

    /// <summary><see cref="StreamingChunk.PlaceAtCell"/> for the pattern's cells.</summary>
    public bool PatternPlaceAtCell;

    /// <summary><see cref="StreamingChunk.Priority"/> for the pattern's cells.</summary>
    public int PatternPriority;

    /// <summary>The scene path the pattern gives cell (<paramref name="x"/>, <paramref name="y"/>).</summary>
    public static string Expand(string pattern, int x, int y) => pattern
        .Replace("{x}", x.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
        .Replace("{y}", y.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);

    /// <summary>The minimum corner of cell (<paramref name="x"/>, <paramref name="y"/>), on the plane.</summary>
    public Vector2 CellMin(int x, int y) => Origin + new Vector2(x, y) * CellSize;

    /// <summary>The cell containing <paramref name="position"/> (a world position; the plane's two axes are used).</summary>
    public StreamingCell CellAt(Vector3 position)
    {
        var p = (OnPlane(position, Plane) - Origin) / MathF.Max(CellSize, 1e-6f);
        return new StreamingCell((int)MathF.Floor(p.X), (int)MathF.Floor(p.Y));
    }

    /// <summary>A world position's coordinates on <paramref name="plane"/>.</summary>
    public static Vector2 OnPlane(Vector3 position, StreamingPlane plane) =>
        plane == StreamingPlane.XZ ? new Vector2(position.X, position.Z) : new Vector2(position.X, position.Y);

    /// <summary>
    /// The distance from <paramref name="point"/> to the nearest point of the square cell whose minimum corner is
    /// <paramref name="min"/>: 0 inside it.
    /// </summary>
    public static float DistanceToCell(Vector2 point, Vector2 min, float size)
    {
        var dx = MathF.Max(MathF.Max(min.X - point.X, 0f), point.X - (min.X + size));
        var dy = MathF.Max(MathF.Max(min.Y - point.Y, 0f), point.Y - (min.Y + size));
        return MathF.Sqrt(dx * dx + dy * dy);
    }
}

/// <summary>
/// Marks an entity whose position keeps the cells around it loaded: the player, the camera, or on a server every
/// player. Its <see cref="WorldMatrix"/> is read once per frame. With no source at all, nothing loads (unless
/// <see cref="WorldStreamer.LoadAll"/>).
/// </summary>
public struct StreamingSource : ITag
{
}

/// <summary>Where a streamed cell is.</summary>
public enum StreamingCellState
{
    /// <summary>Not loaded (or not a cell of the world).</summary>
    Unloaded,

    /// <summary>Its scene is loading in the background.</summary>
    Loading,

    /// <summary>Its scene is spawned in the world.</summary>
    Loaded,

    /// <summary>The load failed; it is tried again after <see cref="WorldStreamer.RetryDelay"/>, or once it goes out of range and comes back.</summary>
    Failed,
}

/// <summary>What happened in a <see cref="StreamingEvent"/>.</summary>
public enum StreamingEventKind
{
    /// <summary>The cell's scene was spawned (and placed at its cell, if asked). Restore the cell's saved state here.</summary>
    Loaded,

    /// <summary>
    /// The cell's entities were deleted: the streamer unloaded it, or something else did (a Single scene load replaces
    /// every additive scene). Save the cell's state <i>before</i> this, see the remarks on <see cref="WorldStreamer"/>.
    /// </summary>
    Unloaded,

    /// <summary>The cell's scene failed to load; <see cref="StreamingEvent.Error"/> says why.</summary>
    Failed,
}

/// <summary>A cell load, unload or failure, read from <see cref="WorldStreamer.Events"/>.</summary>
/// <param name="Kind">What happened.</param>
/// <param name="Cell">The cell.</param>
/// <param name="Instance">The scene instance (<see cref="SceneManager"/>) of the cell's content.</param>
/// <param name="Scene">The cell's scene path.</param>
/// <param name="Error">Why a load failed; otherwise null.</param>
public readonly record struct StreamingEvent(StreamingEventKind Kind, StreamingCell Cell, SceneInstance Instance, string Scene, string? Error = null);

/// <summary>
/// Loads and unloads the cells of a <see cref="StreamingWorld"/> by distance to the <see cref="StreamingSource"/>s, through
/// <see cref="SceneManager"/> additive loads: in the background, with hysteresis, within per-frame budgets. A resource
/// added by <see cref="WorldStreamingPlugin"/>. Headless, so a server streams the same way, or loads everything
/// (<see cref="LoadAll"/>).
/// </summary>
/// <remarks>
/// <para><b>Each frame</b> (in <see cref="Phase.First"/>, right after <see cref="SceneManager"/> switches in finished
/// loads): measure each cell's distance to the nearest source; unload cells past
/// <see cref="StreamingWorld.UnloadDistance"/> (at most <see cref="MaxUnloadsPerFrame"/>); then start loading cells within
/// <see cref="StreamingWorld.LoadDistance"/>, highest <see cref="StreamingChunk.Priority"/> first and then nearest, at most
/// <see cref="MaxLoadsPerFrame"/> per frame, <see cref="MaxPendingLoads"/> at once, and <see cref="MaxLoadedCells"/> in
/// all. When the cap is reached, a better cell evicts the worst loaded one that is out of load range.</para>
/// <para><b>No source, no change.</b> A frame with no source at all (the player entity was destroyed to respawn, or its
/// tag removed for a cutscene) neither loads nor unloads anything: the cells stay as they were until a source exists
/// again, then stream from its position. To empty the world on purpose, call <see cref="Use"/> with null or
/// <see cref="Unload"/> the cells.</para>
/// <para><b>Events.</b> <see cref="Events"/> lists the cells loaded, unloaded and failed this frame, for the rest of the
/// frame. A cell's entities are deleted when it unloads, so its runtime state (opened chests, killed enemies) is lost
/// unless the game keeps it.</para>
/// <para><b>Cell state is the game's.</b> Two common patterns: keep it in a game resource keyed by
/// <see cref="StreamingCell"/> and persisted with <c>SaveGames</c>, applying it on <see cref="StreamingEventKind.Loaded"/>
/// and updating it as things happen (an unloaded cell's entities are already gone, so don't wait for
/// <see cref="StreamingEventKind.Unloaded"/> to read them); or call <see cref="Unload"/> yourself after saving. The
/// world-streaming guide shows both.</para>
/// <para><b>Not a world partition.</b> It streams whole scenes per cell; it doesn't stream terrain levels of detail, merge
/// cells or move the world's origin.</para>
/// </remarks>
public sealed class WorldStreamer
{
    /// <summary>A cell of the streamed world and its scene's state.</summary>
    private struct Cell
    {
        public StreamingChunk Chunk;
        public Vector2 Min;
        public StreamingCellState State;
        public SceneInstance Instance;
        public double RetryAt;
        public float Distance;
    }

    private readonly SceneManager _manager;
    private readonly World _world;
    private readonly AssetServer? _assets;
    private readonly ILogger _log;
    private readonly Dictionary<int, int> _byInstance = new();
    private readonly Dictionary<StreamingCell, int> _byCell = new();
    private readonly List<Entity> _roots = [];
    private Cell[] _cells = [];
    private readonly Comparison<int> _loadOrder; // CompareLoadOrder, cached: sorting with it allocates nothing
    private int _cellCount;
    private int[] _order = [];
    private Vector3[] _sources = new Vector3[8];
    private int _sourceCount;
    private List<StreamingEvent> _events = [];
    private List<StreamingEvent> _nextEvents = [];
    private bool _inUpdate;
    private Query<SceneMember>? _members;

    /// <summary>Creates a streamer that loads through <paramref name="manager"/>.</summary>
    /// <param name="world">The world cells spawn into (the manager's).</param>
    /// <param name="manager">The scene manager that loads and unloads the cells.</param>
    /// <param name="assets">Checks which <see cref="StreamingWorld.Pattern"/> files exist; null treats them all as existing.</param>
    /// <param name="log">
    /// Where the streamer notes a failed cell and when it retries it (Information; the scene manager already logs the
    /// load error itself); null discards them.
    /// </param>
    public WorldStreamer(World world, SceneManager manager, AssetServer? assets = null, ILogger? log = null)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(manager);
        _world = world;
        _manager = manager;
        _assets = assets;
        _log = log ?? NullLogger.Instance;
        _loadOrder = CompareLoadOrder;
    }

    /// <summary>The world being streamed, or null before <see cref="Use"/>.</summary>
    public StreamingWorld? World { get; private set; }

    /// <summary>Whether streaming runs. While false nothing loads or unloads; what is loaded stays. Defaults to true.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Load every cell regardless of sources and distance, and never unload: for a server that simulates the whole
    /// world, or a small world. The per-frame budgets still apply; <see cref="MaxLoadedCells"/> doesn't. Defaults to false.
    /// </summary>
    public bool LoadAll { get; set; }

    /// <summary>The most loads started per frame. Defaults to 2; at least 1.</summary>
    public int MaxLoadsPerFrame
    {
        get;
        set => field = Math.Max(1, value);
    } = 2;

    /// <summary>The most cells loading at once (started but not spawned yet). Defaults to 4; at least 1.</summary>
    public int MaxPendingLoads
    {
        get;
        set => field = Math.Max(1, value);
    } = 4;

    /// <summary>The most cells unloaded per frame (deleting entities costs time too). Defaults to 4; at least 1.</summary>
    public int MaxUnloadsPerFrame
    {
        get;
        set => field = Math.Max(1, value);
    } = 4;

    /// <summary>The most cells loaded or loading at once, ignored with <see cref="LoadAll"/>. Defaults to 64; at least 1.</summary>
    public int MaxLoadedCells
    {
        get;
        set => field = Math.Max(1, value);
    } = 64;

    /// <summary>Real seconds before a failed cell is tried again while it is still in range. Defaults to 5.</summary>
    public double RetryDelay { get; set; } = 5;

    /// <summary>Cells loaded, unloaded and failed this frame (see <see cref="StreamingEvent"/>).</summary>
    public ReadOnlySpan<StreamingEvent> Events => CollectionsMarshal.AsSpan(_events);

    /// <summary>The number of cells in the world.</summary>
    public int CellCount => _cellCount;

    /// <summary>The number of cells spawned in the world.</summary>
    public int LoadedCount { get; private set; }

    /// <summary>The number of cells loading.</summary>
    public int PendingCount { get; private set; }

    /// <summary>
    /// Streams <paramref name="world"/> from now on. Cells of the previous world are unloaded (with
    /// <see cref="StreamingEventKind.Unloaded"/> events); pass null to just unload everything.
    /// </summary>
    /// <remarks>Reads the world's cells now: changing the object afterwards has no effect until the next call.</remarks>
    public void Use(StreamingWorld? world)
    {
        UnloadEverything();
        _byCell.Clear();
        _cellCount = 0;
        World = world;
        if (world == null) return;
        if (world.Chunks != null)
            foreach (var chunk in world.Chunks)
            {
                if (string.IsNullOrEmpty(chunk.Scene)) continue;
                AddCell(world, chunk);
            }
        if (!string.IsNullOrEmpty(world.Pattern))
            for (var y = world.PatternMinY; y <= world.PatternMaxY; y++)
                for (var x = world.PatternMinX; x <= world.PatternMaxX; x++)
                {
                    if (_byCell.ContainsKey(new StreamingCell(x, y))) continue;
                    var path = StreamingWorld.Expand(world.Pattern, x, y);
                    if (_assets != null && !_assets.Files.Exists(Path.GetFullPath(path, _assets.Root))) continue;
                    AddCell(world, new StreamingChunk(x, y, path, world.PatternPriority, world.PatternPlaceAtCell));
                }
        _order = new int[_cellCount];
    }

    private void AddCell(StreamingWorld world, in StreamingChunk chunk)
    {
        var key = new StreamingCell(chunk.X, chunk.Y);
        if (_byCell.ContainsKey(key)) return; // the first entry for a cell wins
        if (_cellCount == _cells.Length) Array.Resize(ref _cells, Math.Max(16, _cells.Length * 2));
        _cells[_cellCount] = new Cell { Chunk = chunk, Min = world.CellMin(chunk.X, chunk.Y), Distance = float.PositiveInfinity };
        _byCell[key] = _cellCount++;
    }

    /// <summary>The state of cell (<paramref name="x"/>, <paramref name="y"/>); <see cref="StreamingCellState.Unloaded"/> for cells the world doesn't have.</summary>
    public StreamingCellState GetState(int x, int y) =>
        _byCell.TryGetValue(new StreamingCell(x, y), out var i) ? _cells[i].State : StreamingCellState.Unloaded;

    /// <summary>The scene instance of a loading or loaded cell.</summary>
    public bool TryGetInstance(int x, int y, out SceneInstance instance)
    {
        instance = default;
        if (!_byCell.TryGetValue(new StreamingCell(x, y), out var i) || _cells[i].State is not (StreamingCellState.Loading or StreamingCellState.Loaded))
            return false;
        instance = _cells[i].Instance;
        return true;
    }

    /// <summary>
    /// Unloads one cell now (deleting its entities), as if it had gone out of range, e.g. after saving its state. It loads
    /// again while a source is within <see cref="StreamingWorld.LoadDistance"/>. Returns false if it isn't loading or loaded.
    /// </summary>
    /// <remarks>A structural change: don't call it while iterating a query.</remarks>
    public bool Unload(int x, int y)
    {
        if (!_byCell.TryGetValue(new StreamingCell(x, y), out var i)) return false;
        if (_cells[i].State is not (StreamingCellState.Loading or StreamingCellState.Loaded)) return false;
        UnloadCell(i);
        return true;
    }

    /// <summary>
    /// Adds a position that keeps cells loaded this frame only, besides the <see cref="StreamingSource"/> entities: a
    /// camera fly-through, or a server's points of interest. Call it every frame, before the streamer runs (in
    /// <see cref="Phase.First"/> before <see cref="SystemOrder.Engine"/> + 110, or in the previous frame's later phases).
    /// </summary>
    public void AddSource(Vector3 position)
    {
        if (_sourceCount == _sources.Length) Array.Resize(ref _sources, _sources.Length * 2);
        _sources[_sourceCount++] = position;
    }

    /// <summary>Runs one streaming step: gathers the source entities' positions, then <see cref="Update(double)"/>. Called by the plugin's system.</summary>
    internal void Step(Query<WorldMatrix> sources, double realTime)
    {
        foreach (var chunk in sources.Chunks)
            foreach (ref readonly var m in chunk.Span1)
                AddSource(m.Value.Translation);
        Update(realTime);
    }

    /// <summary>
    /// Processes the scene manager's events and starts and stops loads for this frame's sources (<see cref="AddSource"/>),
    /// then forgets them. <paramref name="realTime"/> is the real (unscaled) clock in seconds, for retries.
    /// </summary>
    internal void Update(double realTime)
    {
        (_events, _nextEvents) = (_nextEvents, _events);
        _nextEvents.Clear();
        _inUpdate = true;
        try
        {
            HandleSceneEvents(realTime);
            if (Enabled && World != null) Stream(realTime);
        }
        finally
        {
            _inUpdate = false;
            _sourceCount = 0;
        }
    }

    private void HandleSceneEvents(double realTime)
    {
        foreach (ref readonly var e in _manager.Events)
        {
            if (!_byInstance.TryGetValue(e.Instance.Id, out var i)) continue;
            ref var cell = ref _cells[i];
            var key = new StreamingCell(cell.Chunk.X, cell.Chunk.Y);
            switch (e.Kind)
            {
                case SceneEventKind.Loaded:
                    cell.State = StreamingCellState.Loaded;
                    PendingCount--;
                    LoadedCount++;
                    if (cell.Chunk.PlaceAtCell) Place(e.Instance.Id, cell.Min);
                    Raise(new StreamingEvent(StreamingEventKind.Loaded, key, e.Instance, cell.Chunk.Scene));
                    break;
                case SceneEventKind.Unloaded: // by someone else: a Single load replaced the additive scenes
                    _byInstance.Remove(e.Instance.Id);
                    if (cell.State == StreamingCellState.Loaded) LoadedCount--;
                    else if (cell.State == StreamingCellState.Loading) PendingCount--;
                    cell.State = StreamingCellState.Unloaded;
                    cell.Instance = default;
                    Raise(new StreamingEvent(StreamingEventKind.Unloaded, key, e.Instance, cell.Chunk.Scene));
                    break;
                case SceneEventKind.Failed:
                    _byInstance.Remove(e.Instance.Id);
                    if (cell.State == StreamingCellState.Loading) PendingCount--;
                    cell.State = StreamingCellState.Failed;
                    cell.Instance = default;
                    cell.RetryAt = realTime + Math.Max(0, RetryDelay);
                    _log.LogInformation("World streaming: cell ({X}, {Y}) ({Scene}) failed to load; retrying in {Delay:0.#} s while it is in range",
                        key.X, key.Y, cell.Chunk.Scene, Math.Max(0, RetryDelay));
                    Raise(new StreamingEvent(StreamingEventKind.Failed, key, e.Instance, cell.Chunk.Scene, e.Error));
                    break;
            }
        }
    }

    private void Stream(double realTime)
    {
        var world = World!;
        // No source this frame (e.g. a respawn between destroying and recreating the player): change nothing, rather
        // than measure every cell as infinitely far and unload the whole world.
        if (_sourceCount == 0 && !LoadAll) return;
        var load = MathF.Max(0f, world.LoadDistance);
        var unload = MathF.Max(load, world.UnloadDistance);
        var size = world.CellSize;

        // Distances, then unload what is out of range.
        var unloads = 0;
        for (var i = 0; i < _cellCount; i++)
        {
            ref var cell = ref _cells[i];
            var distance = float.PositiveInfinity;
            for (var s = 0; s < _sourceCount; s++)
                distance = MathF.Min(distance, StreamingWorld.DistanceToCell(StreamingWorld.OnPlane(_sources[s], world.Plane), cell.Min, size));
            cell.Distance = distance;
            if (LoadAll || distance <= unload) continue;
            if (cell.State == StreamingCellState.Failed) cell.State = StreamingCellState.Unloaded; // out of range: forget the failure
            else if (cell.State == StreamingCellState.Loading) UnloadCell(i); // cancelling is free
            else if (cell.State == StreamingCellState.Loaded && unloads < MaxUnloadsPerFrame)
            {
                UnloadCell(i);
                unloads++;
            }
        }

        // Candidates: wanted and not loaded, best first.
        var count = 0;
        for (var i = 0; i < _cellCount; i++)
        {
            ref readonly var cell = ref _cells[i];
            if (!LoadAll && !(cell.Distance <= load)) continue;
            if (cell.State == StreamingCellState.Unloaded || (cell.State == StreamingCellState.Failed && realTime >= cell.RetryAt))
                _order[count++] = i;
        }
        if (count == 0) return;
        _order.AsSpan(0, count).Sort(_loadOrder);

        var started = 0;
        for (var k = 0; k < count && started < MaxLoadsPerFrame && PendingCount < MaxPendingLoads; k++)
        {
            var i = _order[k];
            if (!LoadAll && LoadedCount + PendingCount >= MaxLoadedCells)
            {
                // At the cap: evict the worst loaded cell that is out of load range, if this one is better.
                var worst = Worst(load);
                if (worst < 0 || unloads >= MaxUnloadsPerFrame || CompareLoadOrder(i, worst) >= 0) break;
                UnloadCell(worst);
                unloads++;
            }
            StartLoad(i);
            started++;
        }
    }

    /// <summary>The loaded cell to evict first: out of load range, lowest priority, farthest. -1 if none.</summary>
    private int Worst(float load)
    {
        var worst = -1;
        for (var i = 0; i < _cellCount; i++)
        {
            ref readonly var cell = ref _cells[i];
            if (cell.State != StreamingCellState.Loaded || cell.Distance <= load) continue;
            if (worst < 0 || CompareLoadOrder(worst, i) < 0) worst = i;
        }
        return worst;
    }

    private void StartLoad(int i)
    {
        ref var cell = ref _cells[i];
        var instance = _manager.Load(cell.Chunk.Scene, SceneLoadMode.Additive);
        cell.Instance = instance;
        cell.State = StreamingCellState.Loading;
        _byInstance[instance.Id] = i;
        PendingCount++;
    }

    private void UnloadCell(int i)
    {
        ref var cell = ref _cells[i];
        var instance = cell.Instance;
        var wasLoaded = cell.State == StreamingCellState.Loaded;
        _byInstance.Remove(instance.Id);
        if (wasLoaded) LoadedCount--;
        else PendingCount--;
        cell.State = StreamingCellState.Unloaded;
        cell.Instance = default;
        _manager.Unload(instance); // a pending load is cancelled (its Failed event is ignored: no longer mapped)
        if (wasLoaded)
            Raise(new StreamingEvent(StreamingEventKind.Unloaded, new StreamingCell(cell.Chunk.X, cell.Chunk.Y), instance, cell.Chunk.Scene));
    }

    private void UnloadEverything()
    {
        for (var i = 0; i < _cellCount; i++)
            if (_cells[i].State is StreamingCellState.Loading or StreamingCellState.Loaded) UnloadCell(i);
            else _cells[i].State = StreamingCellState.Unloaded;
    }

    /// <summary>Moves a loaded instance's top-level entities by the cell origin (teleporting, so nothing smears).</summary>
    private void Place(int instance, Vector2 min)
    {
        var offset = World!.Plane == StreamingPlane.XZ ? new Vector3(min.X, 0, min.Y) : new Vector3(min.X, min.Y, 0);
        _members ??= _world.Query<SceneMember>();
        _roots.Clear();
        foreach (var chunk in _members.Chunks)
        {
            var members = chunk.Span1;
            var entities = chunk.Entities;
            for (var k = 0; k < members.Length; k++)
                if (members[k].Instance == instance) _roots.Add(entities[k]);
        }
        foreach (var root in _roots)
        {
            if (root.TryGet<Transform3D>(out var t3)) root.Teleport(t3 with { Position = t3.Position + offset });
            else if (root.TryGet<Transform2D>(out var t2)) root.Teleport(t2 with { Position = t2.Position + new Vector2(offset.X, offset.Y) });
        }
        _roots.Clear();
    }

    private void Raise(StreamingEvent e) => (_inUpdate ? _events : _nextEvents).Add(e);

    /// <summary>Load order of two cells: higher priority, then nearer, then lower index (stable). Negative when <paramref name="a"/> loads first.</summary>
    private int CompareLoadOrder(int a, int b)
    {
        ref readonly var x = ref _cells[a];
        ref readonly var y = ref _cells[b];
        var c = y.Chunk.Priority.CompareTo(x.Chunk.Priority);
        if (c != 0) return c;
        c = x.Distance.CompareTo(y.Distance);
        return c != 0 ? c : a.CompareTo(b);
    }
}

/// <summary>
/// Adds the <see cref="WorldStreamer"/> resource and its system, which runs in <see cref="Phase.First"/> right after the
/// <see cref="SceneManager"/>. Opt-in: add it to games with streamed worlds (client and server). Needs
/// <see cref="ScenesPlugin"/> (a default plugin).
/// </summary>
/// <remarks>
/// <code>
/// app.AddPlugin(new WorldStreamingPlugin());
/// app.OnStartup(a =>
/// {
///     var data = a.Resources.Get&lt;DataAssets&gt;();
///     var streamer = a.Resources.Get&lt;WorldStreamer&gt;();
///     streamer.Use(data.Get(data.LoadNow&lt;StreamingWorld&gt;("world.streaming.data.json")));
/// });
/// // and tag the player: player.AddTag&lt;StreamingSource&gt;();
/// </code>
/// </remarks>
public sealed class WorldStreamingPlugin : IPlugin
{
    /// <summary>The <see cref="SystemOrder"/> of the streaming system in <see cref="Phase.First"/>: after the scene manager (Engine + 100) and its link refresh.</summary>
    public const int SystemOrderInFirst = SystemOrder.Engine + 110;

    /// <inheritdoc />
    public void Build(App app)
    {
        if (!app.Resources.TryGet<SceneManager>(out var manager))
            throw new InvalidOperationException("WorldStreamingPlugin needs the SceneManager resource: keep DefaultPlugins.Scenes.");
        app.Resources.TryGet<AssetServer>(out var assets);
        var streamer = app.Resources.GetOrInsert(() => new WorldStreamer(app.World, manager, assets, app.CreateLogger<WorldStreamer>()));
        app.AddSystem(Phase.First, new WorldStreamerSystem(streamer), SystemOrderInFirst);
    }

    /// <summary>Steps the streamer with this frame's streaming sources.</summary>
    private sealed class WorldStreamerSystem(WorldStreamer streamer) : GameSystem
    {
        private Query<WorldMatrix> _sources = null!;

        protected override void OnAttach() => _sources = World.Query<WorldMatrix>().WithTag<StreamingSource>();

        protected override void OnUpdate() => streamer.Step(_sources, App.Time.RealElapsed);
    }
}

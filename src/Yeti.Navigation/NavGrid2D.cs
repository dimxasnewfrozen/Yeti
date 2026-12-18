using System.Numerics;
using Yeti.Tilemaps;

namespace Yeti.Navigation;

/// <summary>Which neighbours a <see cref="NavGrid2D"/> path may step to.</summary>
public enum NavGridConnectivity
{
    /// <summary>Up, down, left and right.</summary>
    Four,

    /// <summary>Also the four diagonals, under <see cref="NavGrid2D.Diagonals"/>.</summary>
    Eight,
}

/// <summary>When a diagonal step is allowed next to blocked cells (8-connectivity).</summary>
public enum NavGridDiagonals
{
    /// <summary>Only when both cells beside the diagonal are walkable: paths never touch a blocked corner. The default.</summary>
    NoCornerCutting,

    /// <summary>When at least one cell beside the diagonal is walkable: paths may brush past a blocked corner, but never squeeze between two.</summary>
    CornerCutting,
}

/// <summary>
/// A 2D navigation grid: a cost per cell and grid A* over it. Fill it from a tile map's collision layers
/// (<see cref="BuildFromTileMap"/>, or add a <see cref="NavGridSource2D"/> to the map entity) or from your own cost
/// data. <see cref="NavigationPlugin"/> inserts one into <c>app.Resources</c>; <see cref="NavAgent"/>s on
/// <see cref="Transforms.Transform2D"/> entities steer on it.
/// </summary>
/// <remarks>
/// <para>
/// Positions are world units (pixels with Yeti's 2D conventions, +Y down). Cell (x, y) covers
/// <c>Origin + (x, y) * CellSize</c> to the next cell. A cost of 0 blocks a cell; 1 is normal ground and higher costs
/// (up to 255) make a path prefer other cells.
/// </para>
/// <para>
/// <see cref="FindPath(Vector2, Vector2, Span{Vector2}, out int)"/> is allocation-free: the A* node pool is sized with
/// the grid. Queries run on the main thread.
/// </para>
/// </remarks>
public sealed class NavGrid2D
{
    private byte[] _costs = [];
    // A* node pool, sized with the grid; _stamp marks which entries belong to the current search.
    private float[] _g = [];
    private int[] _parent = [];
    private int[] _stamp = [];
    private byte[] _state = []; // 1 open, 2 closed
    private int[] _heap = [];
    private int[] _heapIndex = [];
    private int _heapCount;
    private int _search;
    private int[] _cellPath = [];

    /// <summary>An empty 0×0 grid with 1-unit cells.</summary>
    public NavGrid2D() : this(0, 0, Vector2.One) { }

    /// <summary>A grid of walkable cells (cost 1).</summary>
    /// <exception cref="ArgumentOutOfRangeException">A size is negative, too big, or the cell size isn't positive.</exception>
    public NavGrid2D(int width, int height, Vector2 cellSize, Vector2 origin = default) => Resize(width, height, cellSize, origin);

    /// <summary>Cells across.</summary>
    public int Width { get; private set; }

    /// <summary>Cells down.</summary>
    public int Height { get; private set; }

    /// <summary>The size of a cell in world units.</summary>
    public Vector2 CellSize { get; private set; }

    /// <summary>The world position of cell (0, 0)'s corner.</summary>
    public Vector2 Origin { get; set; }

    /// <summary>Goes up every time cells change. Agents re-plan on a change.</summary>
    public int Version { get; private set; }

    /// <summary>Four or eight neighbours. Defaults to <see cref="NavGridConnectivity.Eight"/>.</summary>
    public NavGridConnectivity Connectivity { get; set; } = NavGridConnectivity.Eight;

    /// <summary>The corner-cutting rule for diagonal steps. Defaults to <see cref="NavGridDiagonals.NoCornerCutting"/>.</summary>
    public NavGridDiagonals Diagonals { get; set; } = NavGridDiagonals.NoCornerCutting;

    /// <summary>
    /// Whether paths are smoothed: corners are dropped while the straight line between their neighbours crosses only
    /// walkable cells no costlier than where it starts. Defaults to true; false returns every cell center.
    /// </summary>
    public bool Smoothing { get; set; } = true;

    /// <summary>The most cells one search expands (0 for no limit). A search that hits it returns a partial path. Defaults to 0.</summary>
    public int MaxSearchNodes { get; set; }

    /// <summary>Resizes and clears the grid to walkable cells (cost 1).</summary>
    /// <exception cref="ArgumentOutOfRangeException">A size is negative, the grid has more than <see cref="TileGrid.MaxCells"/> cells, or the cell size isn't positive.</exception>
    public void Resize(int width, int height, Vector2 cellSize, Vector2 origin = default)
    {
        if (width < 0 || height < 0 || (long)width * height > TileGrid.MaxCells)
            throw new ArgumentOutOfRangeException(nameof(width), $"The grid must be non-negative and at most TileGrid.MaxCells ({TileGrid.MaxCells}) cells.");
        if (!(cellSize.X > 0) || !(cellSize.Y > 0) || !float.IsFinite(cellSize.X) || !float.IsFinite(cellSize.Y))
            throw new ArgumentOutOfRangeException(nameof(cellSize), "Cells must have a positive, finite size.");
        var n = width * height;
        if (_costs.Length != n)
        {
            _costs = new byte[n];
            _g = new float[n];
            _parent = new int[n];
            _stamp = new int[n];
            _state = new byte[n];
            _heap = new int[n];
            _heapIndex = new int[n];
            _cellPath = new int[n];
            _fKey = new float[n];
            _search = 0;
        }
        Array.Fill(_costs, (byte)1);
        Width = width;
        Height = height;
        CellSize = cellSize;
        Origin = origin;
        Version++;
    }

    /// <summary>Whether (x, y) is inside the grid.</summary>
    public bool Contains(int x, int y) => (uint)x < (uint)Width && (uint)y < (uint)Height;

    /// <summary>The cost of a cell: 0 blocked, 1 normal, higher is costlier. 0 outside the grid.</summary>
    public byte GetCost(int x, int y) => Contains(x, y) ? _costs[y * Width + x] : (byte)0;

    /// <summary>Sets the cost of a cell (0 blocks it). Ignored outside the grid.</summary>
    public void SetCost(int x, int y, byte cost)
    {
        if (!Contains(x, y) || _costs[y * Width + x] == cost) return;
        _costs[y * Width + x] = cost;
        Version++;
    }

    /// <summary>Whether a cell is walkable (cost above 0).</summary>
    public bool IsWalkable(int x, int y) => GetCost(x, y) != 0;

    /// <summary>Makes a cell walkable (cost 1) or blocked (0).</summary>
    public void SetWalkable(int x, int y, bool walkable) => SetCost(x, y, walkable ? (byte)1 : (byte)0);

    /// <summary>Sets the cost of every cell a world rectangle overlaps.</summary>
    public void SetCost(Rect area, byte cost)
    {
        var (x0, y0) = WorldToCell(new Vector2(area.X, area.Y));
        var (x1, y1) = WorldToCell(new Vector2(area.X + area.Width, area.Y + area.Height) - new Vector2(1e-4f));
        x0 = Math.Max(0, x0); y0 = Math.Max(0, y0);
        x1 = Math.Min(Width - 1, x1); y1 = Math.Min(Height - 1, y1);
        var changed = false;
        for (var y = y0; y <= y1; y++)
            for (var x = x0; x <= x1; x++)
            {
                ref var c = ref _costs[y * Width + x];
                if (c == cost) continue;
                c = cost;
                changed = true;
            }
        if (changed) Version++;
    }

    /// <summary>The cell containing a world position (may be outside the grid).</summary>
    public (int X, int Y) WorldToCell(Vector2 position)
    {
        var p = (position - Origin) / CellSize;
        return ((int)MathF.Floor(p.X), (int)MathF.Floor(p.Y));
    }

    /// <summary>The world position of a cell's center.</summary>
    public Vector2 CellCenter(int x, int y) => Origin + new Vector2((x + 0.5f) * CellSize.X, (y + 0.5f) * CellSize.Y);

    /// <summary>
    /// Resizes the grid to cover a tile map and blocks every solid cell of its collision layers (like Yeti.Physics2D's
    /// tile collision: a cell is solid when it isn't empty and <paramref name="tileSet"/> says its tile is). The map's
    /// own cell size is used; rotation and scale are ignored.
    /// </summary>
    /// <param name="map">The map.</param>
    /// <param name="tileSet">Its tileset, or null (every tile is solid).</param>
    /// <param name="mapPosition">The map entity's world position.</param>
    /// <returns>False if the map has no cell size (no tileset and no <see cref="TileMap2D.CellSize"/>) or no cells.</returns>
    public bool BuildFromTileMap(in TileMap2D map, TileSet? tileSet, Vector2 mapPosition)
    {
        if (!map.TryGetCellSize(tileSet, out var cell) || !(cell.X > 0) || !(cell.Y > 0)) return false;
        // Cover every layer's cells, collision or not, so the floor around walls is walkable.
        int minX = int.MaxValue, minY = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue;
        foreach (ref readonly var layer in (map.Layers ?? []).AsSpan())
        {
            if (layer.Tiles is not { Width: > 0, Height: > 0 } g) continue;
            var ox = (int)MathF.Floor(layer.Offset.X / cell.X);
            var oy = (int)MathF.Floor(layer.Offset.Y / cell.Y);
            minX = Math.Min(minX, g.Origin.X + ox);
            minY = Math.Min(minY, g.Origin.Y + oy);
            maxX = Math.Max(maxX, g.Origin.X + ox + g.Width);
            maxY = Math.Max(maxY, g.Origin.Y + oy + g.Height);
        }
        if (minX == int.MaxValue) return false;
        Resize(maxX - minX, maxY - minY, cell, mapPosition + new Vector2(minX * cell.X, minY * cell.Y));
        foreach (ref readonly var layer in (map.Layers ?? []).AsSpan())
        {
            if (!layer.Collision || layer.Tiles is not { Width: > 0 } g) continue;
            var cells = g.Cells;
            var ox = (int)MathF.Floor(layer.Offset.X / cell.X) + g.Origin.X - minX;
            var oy = (int)MathF.Floor(layer.Offset.Y / cell.Y) + g.Origin.Y - minY;
            for (var y = 0; y < g.Height; y++)
                for (var x = 0; x < g.Width; x++)
                {
                    var c = cells[y * g.Width + x];
                    if (!c.IsEmpty && (tileSet == null || tileSet.IsSolid(c.Tile)))
                        _costs[(y + oy) * Width + x + ox] = 0;
                }
        }
        Version++;
        return true;
    }

    // ---------------------------------------------------------------- queries

    /// <summary>
    /// Finds a path and writes its corners (start, turns, end) to <paramref name="corners"/>. Allocation-free.
    /// </summary>
    /// <param name="start">Where the path starts. A start in a blocked cell uses the nearest walkable neighbour.</param>
    /// <param name="end">Where it should end.</param>
    /// <param name="corners">Receives the corners; its length is the most corners returned (at least 2).</param>
    /// <param name="cornerCount">How many corners were written.</param>
    /// <returns><see cref="NavPathStatus.Complete"/>; <see cref="NavPathStatus.Partial"/> when the end is blocked or
    /// unreachable (the path leads to the reachable cell nearest to it) or the buffer was too small; or
    /// <see cref="NavPathStatus.Failed"/> when the start is outside the grid or walled in.</returns>
    public NavPathStatus FindPath(Vector2 start, Vector2 end, Span<Vector2> corners, out int cornerCount)
    {
        cornerCount = 0;
        if (corners.Length < 2) throw new ArgumentException("The corner buffer needs room for at least 2 corners.", nameof(corners));
        if (Width == 0 || !float.IsFinite(start.X) || !float.IsFinite(start.Y) || !float.IsFinite(end.X) || !float.IsFinite(end.Y))
            return NavPathStatus.Failed;
        var (sx, sy) = WorldToCell(start);
        if (!Contains(sx, sy)) return NavPathStatus.Failed;
        if (!IsWalkable(sx, sy) && !NearestWalkableNeighbour(ref sx, ref sy)) return NavPathStatus.Failed;
        var (ex, ey) = WorldToCell(end);
        var endInside = Contains(ex, ey);
        ex = Math.Clamp(ex, 0, Width - 1);
        ey = Math.Clamp(ey, 0, Height - 1);

        var reached = Search(sy * Width + sx, ey * Width + ex, out var best);
        var goal = reached ? ey * Width + ex : best;
        var complete = reached && endInside;

        // Walk the parents back into _cellPath (goal first).
        var n = 0;
        for (var c = goal; c >= 0; c = _parent[c]) _cellPath[n++] = c;
        Array.Reverse(_cellPath, 0, n);

        var endPoint = complete ? end : CellCenter(goal % Width, goal / Width);
        var status = complete ? NavPathStatus.Complete : NavPathStatus.Partial;
        var written = 0;
        corners[written++] = start;
        if (Smoothing)
        {
            var anchor = 0;
            while (anchor < n - 1)
            {
                var next = anchor + 1;
                while (next + 1 < n && LineOfSight(_cellPath[anchor], _cellPath[next + 1])) next++;
                if (next == n - 1) break;
                if (!Add(corners, ref written, CellCenter(_cellPath[next] % Width, _cellPath[next] / Width))) return Truncated(out cornerCount, written);
                anchor = next;
            }
        }
        else
        {
            for (var i = 1; i < n - 1; i++)
                if (!Add(corners, ref written, CellCenter(_cellPath[i] % Width, _cellPath[i] / Width))) return Truncated(out cornerCount, written);
        }
        if (!Add(corners, ref written, endPoint)) return Truncated(out cornerCount, written);
        cornerCount = written;
        return status;
    }

    private Vector2[] _listCorners = [];

    /// <summary>
    /// Like <see cref="FindPath(Vector2, Vector2, Span{Vector2}, out int)"/>, into a list (cleared first). Allocation-free
    /// while the list has room, once a scratch buffer of <paramref name="maxCorners"/> has been grown (kept for reuse).
    /// </summary>
    public NavPathStatus FindPath(Vector2 start, Vector2 end, List<Vector2> corners, int maxCorners = 256)
    {
        ArgumentNullException.ThrowIfNull(corners);
        corners.Clear();
        maxCorners = Math.Max(2, maxCorners);
        if (_listCorners.Length < maxCorners) _listCorners = new Vector2[maxCorners];
        var buffer = _listCorners.AsSpan(0, maxCorners);
        var status = FindPath(start, end, buffer, out var n);
        for (var i = 0; i < n; i++) corners.Add(buffer[i]);
        return status;
    }

    /// <summary>Whether the straight line between two world points crosses only walkable cells (under <see cref="Diagonals"/>).</summary>
    public bool HasLineOfSight(Vector2 from, Vector2 to)
    {
        var (ax, ay) = WorldToCell(from);
        var (bx, by) = WorldToCell(to);
        if (!Contains(ax, ay) || !Contains(bx, by)) return false;
        return Traverse((from - Origin) / CellSize, (to - Origin) / CellSize, byte.MaxValue);
    }

    /// <summary>The center of the walkable cell nearest to <paramref name="position"/>, searching up to <paramref name="maxCells"/> rings out.</summary>
    /// <returns>False if there is none in range.</returns>
    public bool ClosestWalkable(Vector2 position, int maxCells, out Vector2 result)
    {
        result = position;
        var (cx, cy) = WorldToCell(position);
        var bestD = float.MaxValue;
        for (var r = 0; r <= maxCells; r++)
        {
            for (var y = cy - r; y <= cy + r; y++)
                for (var x = cx - r; x <= cx + r; x++)
                {
                    if (Math.Max(Math.Abs(x - cx), Math.Abs(y - cy)) != r || !IsWalkable(x, y)) continue;
                    var c = CellCenter(x, y);
                    var d = Vector2.DistanceSquared(c, position);
                    if (d < bestD) { bestD = d; result = c; }
                }
            if (bestD < float.MaxValue) return true;
        }
        return false;
    }

    private static bool Add(Span<Vector2> corners, ref int written, Vector2 p)
    {
        if (written >= corners.Length) return false;
        corners[written++] = p;
        return true;
    }

    private static NavPathStatus Truncated(out int count, int written)
    {
        count = written;
        return NavPathStatus.Partial;
    }

    private bool NearestWalkableNeighbour(ref int x, ref int y)
    {
        for (var dy = -1; dy <= 1; dy++)
            for (var dx = -1; dx <= 1; dx++)
                if (IsWalkable(x + dx, y + dy))
                {
                    x += dx;
                    y += dy;
                    return true;
                }
        return false;
    }

    /// <summary>A* from start to goal. Returns whether the goal was reached; <paramref name="best"/> is the expanded cell closest to it.</summary>
    private bool Search(int start, int goal, out int best)
    {
        if (++_search == int.MaxValue)
        {
            Array.Clear(_stamp);
            _search = 1;
        }
        var stamp = _search;
        var w = Width;
        var gx = goal % w;
        var gy = goal / w;
        var eight = Connectivity == NavGridConnectivity.Eight;
        _heapCount = 0;
        Open(start, 0, -1, H(start % w, start / w, gx, gy, eight), stamp);
        best = start;
        var bestH = float.MaxValue;
        var expanded = 0;
        while (_heapCount > 0)
        {
            var cur = Pop();
            _state[cur] = 2;
            var cx = cur % w;
            var cy = cur / w;
            var h = H(cx, cy, gx, gy, eight);
            if (h < bestH) { bestH = h; best = cur; }
            if (cur == goal) return true;
            if (MaxSearchNodes > 0 && ++expanded >= MaxSearchNodes) return false;
            for (var dir = 0; dir < (eight ? 8 : 4); dir++)
            {
                var dx = Dx[dir];
                var dy = Dy[dir];
                var nx = cx + dx;
                var ny = cy + dy;
                if (!Contains(nx, ny)) continue;
                var ni = ny * w + nx;
                var cost = _costs[ni];
                if (cost == 0) continue;
                if (dx != 0 && dy != 0 && !DiagonalAllowed(cx, cy, dx, dy)) continue;
                if (_stamp[ni] == stamp && _state[ni] == 2) continue;
                var g = _g[cur] + (dx != 0 && dy != 0 ? 1.41421356f : 1f) * cost;
                if (_stamp[ni] == stamp)
                {
                    if (g >= _g[ni]) continue;
                    _g[ni] = g;
                    _parent[ni] = cur;
                    SiftUp(_heapIndex[ni], g + H(nx, ny, gx, gy, eight));
                }
                else
                {
                    Open(ni, g, cur, g + H(nx, ny, gx, gy, eight), stamp);
                }
            }
        }
        return false;
    }

    private static readonly int[] Dx = [1, -1, 0, 0, 1, 1, -1, -1];
    private static readonly int[] Dy = [0, 0, 1, -1, 1, -1, 1, -1];

    private bool DiagonalAllowed(int x, int y, int dx, int dy)
    {
        var a = IsWalkable(x + dx, y);
        var b = IsWalkable(x, y + dy);
        return Diagonals == NavGridDiagonals.NoCornerCutting ? a && b : a || b;
    }

    private static float H(int x, int y, int gx, int gy, bool eight)
    {
        var dx = Math.Abs(x - gx);
        var dy = Math.Abs(y - gy);
        return eight ? Math.Max(dx, dy) + 0.41421356f * Math.Min(dx, dy) : dx + dy;
    }

    // Binary min-heap on f = g + h (per cell in _fKey).
    private float[] _fKey = [];

    private void Open(int cell, float g, int parent, float f, int stamp)
    {
        _stamp[cell] = stamp;
        _state[cell] = 1;
        _g[cell] = g;
        _parent[cell] = parent;
        _fKey[cell] = f;
        var i = _heapCount++;
        _heap[i] = cell;
        _heapIndex[cell] = i;
        SiftUp(i, f);
    }

    private void SiftUp(int i, float f)
    {
        var cell = _heap[i];
        _fKey[cell] = f;
        while (i > 0)
        {
            var p = (i - 1) >> 1;
            var pc = _heap[p];
            if (_fKey[pc] <= f) break;
            _heap[i] = pc;
            _heapIndex[pc] = i;
            i = p;
        }
        _heap[i] = cell;
        _heapIndex[cell] = i;
    }

    private int Pop()
    {
        var top = _heap[0];
        var last = _heap[--_heapCount];
        if (_heapCount > 0)
        {
            var f = _fKey[last];
            var i = 0;
            while (true)
            {
                var l = 2 * i + 1;
                if (l >= _heapCount) break;
                var r = l + 1;
                var c = r < _heapCount && _fKey[_heap[r]] < _fKey[_heap[l]] ? r : l;
                if (_fKey[_heap[c]] >= f) break;
                _heap[i] = _heap[c];
                _heapIndex[_heap[i]] = i;
                i = c;
            }
            _heap[i] = last;
            _heapIndex[last] = i;
        }
        return top;
    }

    private bool LineOfSight(int a, int b)
    {
        var w = Width;
        var from = new Vector2(a % w + 0.5f, a / w + 0.5f);
        var to = new Vector2(b % w + 0.5f, b / w + 0.5f);
        return Traverse(from, to, _costs[a]);
    }

    /// <summary>
    /// Walks the cells a segment (in cell units) crosses (Amanatides–Woo). Each must be walkable and cost at most
    /// <paramref name="maxCost"/>; where the segment passes exactly through a cell corner, the diagonal rule decides.
    /// </summary>
    private bool Traverse(Vector2 from, Vector2 to, byte maxCost)
    {
        var x = (int)MathF.Floor(from.X);
        var y = (int)MathF.Floor(from.Y);
        var ex = (int)MathF.Floor(to.X);
        var ey = (int)MathF.Floor(to.Y);
        var d = to - from;
        var stepX = d.X > 0 ? 1 : d.X < 0 ? -1 : 0;
        var stepY = d.Y > 0 ? 1 : d.Y < 0 ? -1 : 0;
        var tDeltaX = stepX != 0 ? MathF.Abs(1f / d.X) : float.MaxValue;
        var tDeltaY = stepY != 0 ? MathF.Abs(1f / d.Y) : float.MaxValue;
        var tMaxX = stepX > 0 ? (x + 1 - from.X) * tDeltaX : stepX < 0 ? (from.X - x) * tDeltaX : float.MaxValue;
        var tMaxY = stepY > 0 ? (y + 1 - from.Y) * tDeltaY : stepY < 0 ? (from.Y - y) * tDeltaY : float.MaxValue;
        if (!Passable(x, y, maxCost)) return false;
        var guard = Math.Abs(ex - x) + Math.Abs(ey - y) + 2;
        while ((x != ex || y != ey) && guard-- > 0)
        {
            if (MathF.Abs(tMaxX - tMaxY) < 1e-5f)
            {
                // Through a corner: the two side cells decide, then step diagonally.
                var a = Passable(x + stepX, y, maxCost);
                var b = Passable(x, y + stepY, maxCost);
                if (Diagonals == NavGridDiagonals.NoCornerCutting ? !(a && b) : !(a || b)) return false;
                x += stepX;
                y += stepY;
                tMaxX += tDeltaX;
                tMaxY += tDeltaY;
            }
            else if (tMaxX < tMaxY)
            {
                x += stepX;
                tMaxX += tDeltaX;
            }
            else
            {
                y += stepY;
                tMaxY += tDeltaY;
            }
            if (!Passable(x, y, maxCost)) return false;
        }
        return true;
    }

    private bool Passable(int x, int y, byte maxCost)
    {
        var c = GetCost(x, y);
        return c != 0 && c <= maxCost;
    }
}

/// <summary>
/// Put on a <see cref="TileMap2D"/> entity to keep the <see cref="NavGrid2D"/> resource built from that map's
/// collision layers (<see cref="NavGrid2D.BuildFromTileMap"/>). The grid is rebuilt when the map's cells, tileset or
/// position change. One source at a time; with several, the first found wins.
/// </summary>
public struct NavGridSource2D : IComponent
{
    /// <summary>Whether the map drives the grid. Defaults to true.</summary>
    public bool Enabled;

    /// <summary>Makes the map drive the grid.</summary>
    public NavGridSource2D() => Enabled = true;
}

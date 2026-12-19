using System.Numerics;

namespace Yeti.Tilemaps;

/// <summary>
/// Turns solid tiles into a few merged rectangles, for physics bridges (Yeti.Physics2D's tile collider) and for games
/// that build their own collision. Headless and physics-agnostic.
/// </summary>
public static class TileCollision
{
    /// <summary>
    /// Adds the merged solid rectangles of every <see cref="TileMapLayer.Collision"/> layer of <paramref name="map"/> to
    /// <paramref name="output"/>, in the map's local pixels (layer offsets included). A cell is solid when it isn't
    /// empty and <paramref name="tileSet"/> says its tile is (<see cref="TileSet.IsSolid"/>; without a tileset, every
    /// tile is). Returns the number added.
    /// </summary>
    /// <param name="map">The map.</param>
    /// <param name="tileSet">Its tileset, or null.</param>
    /// <param name="cellSize">The cell size (see <see cref="TileMap2D.TryGetCellSize"/>).</param>
    /// <param name="output">Receives the rectangles; not cleared.</param>
    /// <param name="scratch">A reusable work buffer (grown as needed), so rebuilding doesn't allocate each time.</param>
    public static int BuildRects(in TileMap2D map, TileSet? tileSet, Vector2 cellSize, List<Rect> output, ref bool[]? scratch)
    {
        ArgumentNullException.ThrowIfNull(output);
        var before = output.Count;
        var layers = map.Layers ?? [];
        foreach (ref readonly var layer in layers.AsSpan())
        {
            if (!layer.Collision || layer.Tiles is not { Width: > 0 } grid) continue;
            var cells = grid.Cells;
            var n = cells.Length;
            if (scratch == null || scratch.Length < n) scratch = new bool[Math.Max(n, (scratch?.Length ?? 0) * 2)];
            for (var i = 0; i < n; i++)
                scratch[i] = !cells[i].IsEmpty && (tileSet == null || tileSet.IsSolid(cells[i].Tile));
            var origin = layer.Offset + new Vector2(grid.Origin.X * cellSize.X, grid.Origin.Y * cellSize.Y);
            Merge(scratch.AsSpan(0, n), grid.Width, grid.Height, origin, cellSize, output);
        }
        return output.Count - before;
    }

    /// <summary>
    /// Merges the true cells of a <paramref name="width"/> × <paramref name="height"/> mask (row by row) into rectangles,
    /// greedily: each run along a row, extended down while the rows below match. The mask is cleared as it goes.
    /// </summary>
    public static void Merge(Span<bool> open, int width, int height, Vector2 origin, Vector2 cellSize, List<Rect> output)
    {
        ArgumentNullException.ThrowIfNull(output);
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                if (!open[y * width + x]) continue;
                var runEnd = x + 1;
                while (runEnd < width && open[y * width + runEnd]) runEnd++;
                var bottom = y + 1;
                while (bottom < height && RowOpen(open, width, bottom, x, runEnd)) bottom++;
                for (var yy = y; yy < bottom; yy++)
                    open.Slice(yy * width + x, runEnd - x).Clear();
                output.Add(new Rect(
                    origin.X + x * cellSize.X,
                    origin.Y + y * cellSize.Y,
                    (runEnd - x) * cellSize.X,
                    (bottom - y) * cellSize.Y));
                x = runEnd - 1;
            }
        }
    }

    private static bool RowOpen(ReadOnlySpan<bool> open, int w, int y, int x0, int x1)
    {
        for (var x = x0; x < x1; x++)
            if (!open[y * w + x]) return false;
        return true;
    }
}

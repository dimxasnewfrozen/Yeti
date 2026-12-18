using System.Globalization;
using System.Text;
using System.Text.Json;
using Yeti.Scenes;

namespace Yeti.Tilemaps;

/// <summary>
/// The cells of one <see cref="TileMapLayer"/>: a rectangle of <see cref="TileCell"/>s that grows when a tile is set
/// outside it, so a map has no fixed size. Coordinates are map cells (+Y down) and may be negative.
/// </summary>
/// <remarks>
/// <para>
/// <b>Changes.</b> Every change bumps <see cref="Version"/>; renderers draw the cells directly and the tile collider
/// (Yeti.Physics2D) rebuilds its boxes when the version (or the grid instance) changes. Change cells only through the
/// methods here, or call <see cref="MarkChanged"/>.
/// </para>
/// <para>
/// <b>Growth.</b> Setting a cell outside the bounds grows them with slack: at least <see cref="GrowthChunk"/> cells and
/// half the current size on the side that grows, so a long drag past the edge costs amortized O(1) per cell rather
/// than a copy of the grid per cell. The slack is empty cells (saved as empty rows or nothing); <see cref="Trim"/>
/// removes it. A grid never grows past <see cref="MaxCells"/>: such a change throws and changes nothing.
/// </para>
/// <para>
/// <b>Scenes.</b> Saved compactly, one run-length encoded string per row (see <see cref="TileGridConverter"/>), and
/// deep-copied per spawned instance and by editor undo and Play/Stop snapshots.
/// </para>
/// </remarks>
public sealed class TileGrid
{
    private TileCell[] _cells;

    /// <summary>
    /// The most cells one grid may hold, when growing and when read from a scene (a guard against runaway painting
    /// and corrupt files). Default 64 Mi cells (256 MiB of cells). A process-wide setting, shared by every App in the
    /// process (a limit on file contents, like <c>SpriteClip.MaxNames</c>): set it once at startup, before loading.
    /// Safe to read and write from any thread.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Set below 1.</exception>
    public static int MaxCells
    {
        get => Volatile.Read(ref _maxCells);
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            Volatile.Write(ref _maxCells, value);
        }
    }

    private static int _maxCells = 64 * 1024 * 1024;

    /// <summary>The least number of cells growth adds on a side (see the remarks). 16.</summary>
    public const int GrowthChunk = 16;

    /// <summary>An empty grid.</summary>
    public TileGrid() => _cells = [];

    /// <summary>A grid of <paramref name="width"/> × <paramref name="height"/> empty cells starting at <paramref name="origin"/>.</summary>
    /// <exception cref="ArgumentOutOfRangeException">A size is negative.</exception>
    public TileGrid(int width, int height, TileCoord origin = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(width);
        ArgumentOutOfRangeException.ThrowIfNegative(height);
        if (width == 0 || height == 0) width = height = 0;
        _cells = new TileCell[width * height];
        Width = width;
        Height = height;
        Origin = origin;
    }

    /// <summary>The map cell of the grid's top-left cell.</summary>
    public TileCoord Origin { get; private set; }

    /// <summary>The width in cells.</summary>
    public int Width { get; private set; }

    /// <summary>The height in cells.</summary>
    public int Height { get; private set; }

    /// <summary>Increases with every change of the cells or the bounds.</summary>
    public int Version { get; private set; }

    /// <summary>All cells, row by row from <see cref="Origin"/>: map cell (x, y) is at <c>(y - Origin.Y) * Width + (x - Origin.X)</c>.</summary>
    public ReadOnlySpan<TileCell> Cells => _cells;

    /// <summary>Whether map cell (<paramref name="x"/>, <paramref name="y"/>) is inside the grid's bounds.</summary>
    public bool Contains(int x, int y) => (uint)(x - Origin.X) < (uint)Width && (uint)(y - Origin.Y) < (uint)Height;

    /// <summary>The cell at map cell (<paramref name="x"/>, <paramref name="y"/>); empty outside the bounds.</summary>
    public TileCell Get(int x, int y) => Contains(x, y) ? _cells[(y - Origin.Y) * Width + x - Origin.X] : default;

    /// <summary>The cell at <paramref name="at"/>; empty outside the bounds.</summary>
    public TileCell Get(TileCoord at) => Get(at.X, at.Y);

    /// <summary>
    /// Sets map cell (<paramref name="x"/>, <paramref name="y"/>), growing the grid to include it if the cell isn't
    /// empty. Returns whether anything changed.
    /// </summary>
    /// <exception cref="InvalidOperationException">Growing would exceed <see cref="MaxCells"/>; nothing changed.</exception>
    public bool Set(int x, int y, TileCell cell)
    {
        if (!Contains(x, y))
        {
            if (cell.IsEmpty) return false;
            EnsureContains(new TileCoord(x, y), new TileCoord(x, y));
        }
        ref var slot = ref _cells[(y - Origin.Y) * Width + x - Origin.X];
        if (slot == cell) return false;
        slot = cell;
        Version++;
        return true;
    }

    /// <summary>Sets the cell at <paramref name="at"/> (see <see cref="Set(int, int, TileCell)"/>).</summary>
    public bool Set(TileCoord at, TileCell cell) => Set(at.X, at.Y, cell);

    /// <summary>
    /// Sets every cell of the rectangle from <paramref name="min"/> to <paramref name="max"/> (inclusive) to
    /// <paramref name="cell"/>, growing the grid once. Returns the number of cells changed.
    /// </summary>
    /// <exception cref="InvalidOperationException">Growing would exceed <see cref="MaxCells"/>; nothing changed.</exception>
    public int Fill(TileCoord min, TileCoord max, TileCell cell)
    {
        var x0 = Math.Min(min.X, max.X); var x1 = Math.Max(min.X, max.X);
        var y0 = Math.Min(min.Y, max.Y); var y1 = Math.Max(min.Y, max.Y);
        if (!cell.IsEmpty) EnsureContains(new TileCoord(x0, y0), new TileCoord(x1, y1));
        var changed = 0;
        for (var y = y0; y <= y1; y++)
            for (var x = x0; x <= x1; x++)
                if (Set(x, y, cell)) changed++;
        return changed;
    }

    /// <summary>
    /// Grows the grid (if needed) so it includes the rectangle from <paramref name="min"/> to <paramref name="max"/>
    /// (inclusive), with slack (see the remarks).
    /// </summary>
    /// <exception cref="InvalidOperationException">The grid would hold more than <see cref="MaxCells"/> cells; nothing changed.</exception>
    public void EnsureContains(TileCoord min, TileCoord max)
    {
        if (Contains(min.X, min.Y) && Contains(max.X, max.Y)) return;
        if (Width == 0)
        {
            Grow(min.X, min.Y, max.X, max.Y, 0, 0, 0, 0);
            return;
        }
        int x0 = Origin.X, y0 = Origin.Y, x1 = Origin.X + Width - 1, y1 = Origin.Y + Height - 1;
        int slackX = Math.Max(GrowthChunk, Width / 2), slackY = Math.Max(GrowthChunk, Height / 2);
        Grow(Math.Min(min.X, x0), Math.Min(min.Y, y0), Math.Max(max.X, x1), Math.Max(max.Y, y1),
            min.X < x0 ? slackX : 0, min.Y < y0 ? slackY : 0, max.X > x1 ? slackX : 0, max.Y > y1 ? slackY : 0);
    }

    private void Grow(long minX, long minY, long maxX, long maxY, int left, int top, int right, int bottom)
    {
        var need = (maxX - minX + 1) * (maxY - minY + 1);
        if (need > MaxCells)
            throw new InvalidOperationException(
                $"The tile layer would grow to {maxX - minX + 1}x{maxY - minY + 1} cells, more than TileGrid.MaxCells ({MaxCells}); paint closer to the existing tiles.");
        // With slack when it fits under the cap; exactly what is needed otherwise.
        long sx0 = minX - left, sy0 = minY - top, sx1 = maxX + right, sy1 = maxY + bottom;
        if ((sx1 - sx0 + 1) * (sy1 - sy0 + 1) > MaxCells || sx0 < int.MinValue || sy0 < int.MinValue || sx1 > int.MaxValue || sy1 > int.MaxValue)
            (sx0, sy0, sx1, sy1) = (minX, minY, maxX, maxY);
        Resize(new TileCoord((int)sx0, (int)sy0), (int)(sx1 - sx0 + 1), (int)(sy1 - sy0 + 1));
    }

    /// <summary>
    /// Changes the bounds to <paramref name="width"/> × <paramref name="height"/> cells from <paramref name="origin"/>,
    /// keeping the cells that stay inside (in map coordinates) and dropping the rest.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">A size is negative, or the grid would hold more than <see cref="MaxCells"/> cells.</exception>
    public void Resize(TileCoord origin, int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(width);
        ArgumentOutOfRangeException.ThrowIfNegative(height);
        if (width == 0 || height == 0) width = height = 0;
        if ((long)width * height > MaxCells)
            throw new ArgumentOutOfRangeException(nameof(width), $"{width}x{height} cells is more than TileGrid.MaxCells ({MaxCells}).");
        var cells = new TileCell[width * height];
        for (var y = 0; y < Height; y++)
        {
            var ty = Origin.Y + y - origin.Y;
            if ((uint)ty >= (uint)height) continue;
            for (var x = 0; x < Width; x++)
            {
                var tx = Origin.X + x - origin.X;
                if ((uint)tx < (uint)width) cells[ty * width + tx] = _cells[y * Width + x];
            }
        }
        _cells = cells;
        Origin = origin;
        Width = width;
        Height = height;
        Version++;
    }

    /// <summary>The bounds of the non-empty cells (inclusive); false if every cell is empty.</summary>
    public bool TryGetUsedBounds(out TileCoord min, out TileCoord max)
    {
        int x0 = int.MaxValue, y0 = int.MaxValue, x1 = int.MinValue, y1 = int.MinValue;
        for (var y = 0; y < Height; y++)
            for (var x = 0; x < Width; x++)
            {
                if (_cells[y * Width + x].IsEmpty) continue;
                x0 = Math.Min(x0, x); x1 = Math.Max(x1, x);
                y0 = Math.Min(y0, y); y1 = Math.Max(y1, y);
            }
        if (x1 < 0)
        {
            min = max = default;
            return false;
        }
        min = new TileCoord(Origin.X + x0, Origin.Y + y0);
        max = new TileCoord(Origin.X + x1, Origin.Y + y1);
        return true;
    }

    /// <summary>Shrinks the bounds to the non-empty cells (or to nothing). Returns whether the bounds changed.</summary>
    public bool Trim()
    {
        if (!TryGetUsedBounds(out var min, out var max))
        {
            if (Width == 0) return false;
            Resize(default, 0, 0);
            return true;
        }
        var w = max.X - min.X + 1;
        var h = max.Y - min.Y + 1;
        if (min == Origin && w == Width && h == Height) return false;
        Resize(min, w, h);
        return true;
    }

    /// <summary>Empties every cell, keeping the bounds.</summary>
    public void Clear()
    {
        Array.Clear(_cells);
        Version++;
    }

    /// <summary>Records a change made some other way, so renderers and colliders pick it up.</summary>
    public void MarkChanged() => Version++;

    /// <summary>A deep copy (with version 0).</summary>
    public TileGrid Clone()
    {
        var copy = new TileGrid { Origin = Origin, Width = Width, Height = Height };
        copy._cells = (TileCell[])_cells.Clone();
        return copy;
    }

    /// <summary>Replaces this grid's bounds and cells with a copy of <paramref name="other"/>'s.</summary>
    public void CopyFrom(TileGrid other)
    {
        ArgumentNullException.ThrowIfNull(other);
        _cells = (TileCell[])other._cells.Clone();
        Origin = other.Origin;
        Width = other.Width;
        Height = other.Height;
        Version++;
    }

    /// <summary>Whether two grids hold the same bounds and cells.</summary>
    public bool ContentEquals(TileGrid? other) =>
        other != null && other.Origin == Origin && other.Width == Width && other.Height == Height
        && _cells.AsSpan().SequenceEqual(other._cells);

    /// <inheritdoc />
    public override string ToString() => $"TileGrid({Width}x{Height} at {Origin.X},{Origin.Y})";

    // ---------------------------------------------------------------- text format

    /// <summary>
    /// One row as run-length text: space-separated tokens, each <c>.</c> (empty) or a tile index with optional
    /// <c>h</c>/<c>v</c>/<c>d</c> flip letters, followed by <c>*n</c> for n repeats. Trailing empty cells are left out.
    /// </summary>
    internal string EncodeRow(int row, StringBuilder sb)
    {
        sb.Clear();
        var start = row * Width;
        var end = start + Width;
        while (end > start && _cells[end - 1].IsEmpty) end--;
        for (var i = start; i < end;)
        {
            var cell = _cells[i];
            var run = 1;
            while (i + run < end && _cells[i + run] == cell) run++;
            if (sb.Length > 0) sb.Append(' ');
            if (cell.IsEmpty) sb.Append('.');
            else
            {
                sb.Append(cell.Tile.ToString(CultureInfo.InvariantCulture));
                if (cell.FlipH) sb.Append('h');
                if (cell.FlipV) sb.Append('v');
                if (cell.FlipD) sb.Append('d');
            }
            if (run > 1) sb.Append('*').Append(run.ToString(CultureInfo.InvariantCulture));
            i += run;
        }
        return sb.ToString();
    }

    /// <summary>Parses a row written by <see cref="EncodeRow"/> into row <paramref name="row"/>.</summary>
    /// <exception cref="FormatException">A bad token, or more cells than the width.</exception>
    internal void DecodeRow(int row, string text)
    {
        var x = 0;
        foreach (var range in text.AsSpan().Split(' '))
        {
            var token = text.AsSpan(range);
            if (token.IsEmpty) continue;
            var run = 1;
            var star = token.IndexOf('*');
            if (star >= 0)
            {
                if (!int.TryParse(token[(star + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out run) || run < 1)
                    throw new FormatException($"Bad repeat count in tile token '{token}'.");
                token = token[..star];
            }
            TileCell cell;
            if (token is ".") cell = default;
            else
            {
                var digits = 0;
                while (digits < token.Length && char.IsAsciiDigit(token[digits])) digits++;
                if (digits == 0 || !int.TryParse(token[..digits], NumberStyles.None, CultureInfo.InvariantCulture, out var tile) || tile > TileCell.MaxTile)
                    throw new FormatException($"Bad tile token '{token}'.");
                bool h = false, v = false, d = false;
                foreach (var c in token[digits..])
                {
                    switch (c)
                    {
                        case 'h': h = true; break;
                        case 'v': v = true; break;
                        case 'd': d = true; break;
                        default: throw new FormatException($"Bad flip letter '{c}' in tile token '{token}'.");
                    }
                }
                cell = new TileCell(tile, h, v, d);
            }
            if (x + run > Width) throw new FormatException($"Row {row} has more than {Width} cells.");
            _cells.AsSpan(row * Width + x, run).Fill(cell);
            x += run;
        }
    }
}

/// <summary>
/// Saves a <see cref="TileGrid"/> in scenes as <c>{ "origin": [x, y], "size": [w, h], "rows": ["0*4 . 3h", ...] }</c>:
/// one run-length string per row (see the row format below), so a 200 × 100 layer is 100 short strings rather than
/// 20 000 numbers, and a painted cell changes one string. Registered by Core for every app.
/// </summary>
/// <remarks>
/// <b>Row format:</b> space-separated tokens, each <c>.</c> for an empty cell or a tile index (0-based) followed by any
/// of <c>h</c>, <c>v</c>, <c>d</c> for flips, then optionally <c>*n</c> to repeat it n times. Trailing empty cells are
/// left out, so an empty row is <c>""</c>. <c>"origin"</c> is left out when it is (0, 0).
/// </remarks>
public sealed class TileGridConverter : SceneValueConverter<TileGrid?>
{
    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, TileGrid? value)
    {
        if (value == null)
        {
            writer.WriteNullValue();
            return;
        }
        writer.WriteStartObject();
        if (value.Origin != default)
        {
            writer.WriteStartArray("origin");
            writer.WriteNumberValue(value.Origin.X);
            writer.WriteNumberValue(value.Origin.Y);
            writer.WriteEndArray();
        }
        writer.WriteStartArray("size");
        writer.WriteNumberValue(value.Width);
        writer.WriteNumberValue(value.Height);
        writer.WriteEndArray();
        writer.WriteStartArray("rows");
        var sb = new StringBuilder();
        for (var y = 0; y < value.Height; y++)
            writer.WriteStringValue(value.EncodeRow(y, sb));
        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    /// <inheritdoc />
    public override TileGrid? Read(JsonElement json)
    {
        if (json.ValueKind == JsonValueKind.Null) return new TileGrid();
        if (json.ValueKind != JsonValueKind.Object) throw new FormatException("A tile grid is an object with \"size\" and \"rows\".");
        var origin = default(TileCoord);
        if (json.TryGetProperty("origin", out var o))
        {
            var (ox, oy) = Pair(o, "origin");
            origin = new TileCoord(ox, oy);
        }
        int w = 0, h = 0;
        if (json.TryGetProperty("size", out var s)) (w, h) = Pair(s, "size");
        if (w < 0 || h < 0 || (long)w * h > TileGrid.MaxCells)
            throw new FormatException($"Bad tile grid size {w}x{h} (at most TileGrid.MaxCells = {TileGrid.MaxCells} cells).");
        var grid = new TileGrid(w, h, origin);
        if (json.TryGetProperty("rows", out var rows))
        {
            if (rows.GetArrayLength() > grid.Height) throw new FormatException($"The tile grid has {rows.GetArrayLength()} rows but a height of {h}.");
            var y = 0;
            foreach (var row in rows.EnumerateArray())
                grid.DecodeRow(y++, row.GetString() ?? "");
        }
        return grid;
    }

    /// <inheritdoc />
    public override TileGrid? Copy(TileGrid? value) => value?.Clone();

    /// <summary>Reads <c>[a, b]</c> (two integers).</summary>
    /// <exception cref="JsonException">It isn't an array of exactly two integers.</exception>
    private static (int A, int B) Pair(JsonElement value, string name)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != 2
            || !value[0].TryGetInt32(out var a) || !value[1].TryGetInt32(out var b))
            throw new JsonException($"A tile grid's \"{name}\" must be an array of two integers, like [10, 4]; it is {value.GetRawText()}.");
        return (a, b);
    }
}

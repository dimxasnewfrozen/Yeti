using System.Runtime.CompilerServices;

namespace Yeti.Tilemaps;

/// <summary>
/// One cell of a <see cref="TileGrid"/>: which tile of the map's <see cref="TileSet"/> it shows, and how it is flipped.
/// <c>default(TileCell)</c> is an empty cell.
/// </summary>
/// <remarks>
/// Packed into one <see cref="uint"/> (<see cref="Raw"/>): the tile index plus one in the low 29 bits, and the
/// horizontal, vertical and diagonal flip flags in the top three bits, as Tiled stores them. A diagonal flip swaps x and
/// y; combined with the other two it gives the 90° rotations.
/// </remarks>
public readonly struct TileCell : IEquatable<TileCell>
{
    private const uint FlagH = 0x8000_0000u, FlagV = 0x4000_0000u, FlagD = 0x2000_0000u;
    private const uint FlagMask = FlagH | FlagV | FlagD;

    /// <summary>The largest tile index a cell can hold.</summary>
    public const int MaxTile = 0x1FFF_FFFE;

    private readonly uint _raw;

    private TileCell(uint raw) => _raw = raw;

    /// <summary>A cell showing tile <paramref name="tile"/> of the tileset, optionally flipped.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="tile"/> is negative or above <see cref="MaxTile"/>.</exception>
    public TileCell(int tile, bool flipH = false, bool flipV = false, bool flipD = false)
    {
        if ((uint)tile > MaxTile) throw new ArgumentOutOfRangeException(nameof(tile), tile, $"A tile index is 0 to {MaxTile}.");
        _raw = (uint)(tile + 1) | (flipH ? FlagH : 0) | (flipV ? FlagV : 0) | (flipD ? FlagD : 0);
    }

    /// <summary>An empty cell.</summary>
    public static TileCell Empty => default;

    /// <summary>A cell from its packed value (see the remarks); the inverse of <see cref="Raw"/>.</summary>
    public static TileCell FromRaw(uint raw) => (raw & ~FlagMask) == 0 ? default : new TileCell(raw);

    /// <summary>The packed value: 0 for an empty cell.</summary>
    public uint Raw => _raw;

    /// <summary>Whether the cell has no tile.</summary>
    public bool IsEmpty
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _raw == 0;
    }

    /// <summary>The tile index in the tileset, or -1 for an empty cell.</summary>
    public int Tile
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (int)(_raw & ~FlagMask) - 1;
    }

    /// <summary>Flipped horizontally.</summary>
    public bool FlipH => (_raw & FlagH) != 0;

    /// <summary>Flipped vertically.</summary>
    public bool FlipV => (_raw & FlagV) != 0;

    /// <summary>Flipped diagonally (x and y swapped).</summary>
    public bool FlipD => (_raw & FlagD) != 0;

    /// <summary>The same tile with other flips (an empty cell stays empty).</summary>
    public TileCell WithFlips(bool flipH, bool flipV, bool flipD) =>
        IsEmpty ? default : new TileCell((_raw & ~FlagMask) | (flipH ? FlagH : 0) | (flipV ? FlagV : 0) | (flipD ? FlagD : 0));

    /// <inheritdoc />
    public bool Equals(TileCell other) => _raw == other._raw;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is TileCell other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => (int)_raw;

    /// <summary>Whether two cells show the same tile with the same flips.</summary>
    public static bool operator ==(TileCell left, TileCell right) => left._raw == right._raw;

    /// <summary>Whether two cells differ.</summary>
    public static bool operator !=(TileCell left, TileCell right) => left._raw != right._raw;

    /// <inheritdoc />
    public override string ToString() => IsEmpty
        ? "TileCell(empty)"
        : $"TileCell({Tile}{(FlipH ? ", H" : "")}{(FlipV ? ", V" : "")}{(FlipD ? ", D" : "")})";
}

/// <summary>A cell position in a tile map, in cells (+Y down). Cell (0, 0) starts at the map entity's origin.</summary>
/// <param name="X">The column.</param>
/// <param name="Y">The row.</param>
public readonly record struct TileCoord(int X, int Y);

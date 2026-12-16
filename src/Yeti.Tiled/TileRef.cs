using System.Runtime.CompilerServices;

namespace Yeti.Tiled;

/// <summary>
/// One cell of a tile layer (or the tile of a tile object): which tileset tile it shows and how it is
/// flipped. Global tile ids and flip bits from the file are already decoded.
/// </summary>
/// <remarks><c>default(TileRef)</c> is an empty cell (<see cref="IsEmpty"/>).</remarks>
public readonly struct TileRef : IEquatable<TileRef>
{
    private const byte FlagH = 1, FlagV = 2, FlagD = 4;

    // Stored as index + 1 so that default(TileRef) is empty.
    private readonly int _tilesetPlusOne;
    private readonly int _localId;
    private readonly byte _flags;

    internal TileRef(int tilesetIndex, int localId, bool flipH, bool flipV, bool flipD)
    {
        _tilesetPlusOne = tilesetIndex + 1;
        _localId = localId;
        _flags = (byte)((flipH ? FlagH : 0) | (flipV ? FlagV : 0) | (flipD ? FlagD : 0));
    }

    /// <summary>An empty cell.</summary>
    public static TileRef Empty => default;

    /// <summary>True if the cell has no tile. Then <see cref="TilesetIndex"/> is -1.</summary>
    public bool IsEmpty
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _tilesetPlusOne == 0;
    }

    /// <summary>Index into <see cref="TileMap.Tilesets"/>, or -1 if <see cref="IsEmpty"/>.</summary>
    public int TilesetIndex
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _tilesetPlusOne - 1;
    }

    /// <summary>The tile id within its tileset (0-based, as shown in Tiled).</summary>
    public int LocalId
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _localId;
    }

    /// <summary>Flipped horizontally.</summary>
    public bool FlipH => (_flags & FlagH) != 0;

    /// <summary>Flipped vertically.</summary>
    public bool FlipV => (_flags & FlagV) != 0;

    /// <summary>Flipped diagonally (swap x and y; combined with H/V this gives 90° rotations).</summary>
    public bool FlipD => (_flags & FlagD) != 0;

    /// <inheritdoc />
    public bool Equals(TileRef other) =>
        _tilesetPlusOne == other._tilesetPlusOne && _localId == other._localId && _flags == other._flags;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is TileRef other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(_tilesetPlusOne, _localId, _flags);

    /// <summary>Whether two refs are the same tile with the same flips.</summary>
    public static bool operator ==(TileRef left, TileRef right) => left.Equals(right);

    /// <summary>Whether two refs differ.</summary>
    public static bool operator !=(TileRef left, TileRef right) => !left.Equals(right);

    /// <inheritdoc />
    public override string ToString() => IsEmpty
        ? "TileRef(empty)"
        : $"TileRef(tileset {TilesetIndex}, id {LocalId}{(FlipH ? ", H" : "")}{(FlipV ? ", V" : "")}{(FlipD ? ", D" : "")})";
}

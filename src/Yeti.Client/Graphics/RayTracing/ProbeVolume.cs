using System.Numerics;

namespace Yeti.Graphics;

/// <summary>A probe grid cell (integer coordinates), in world cells or in the volume's storage slots.</summary>
internal readonly record struct ProbeCell(int X, int Y, int Z)
{
    /// <summary>The cell as a vector.</summary>
    public Vector3 ToVector() => new(X, Y, Z);
}

/// <summary>
/// The irradiance probe volume's math (M23b B3a, <see cref="RayTracedGlobalIllumination"/>), pure so the tests drive it,
/// mirrored by yeti_gi.glsl and the GI kernels:
/// <list type="bullet">
/// <item>The volume is a box of probe counts centred on its anchor, snapped to whole cells of the spacing: probe (i, j, k)
/// of the volume stands at (origin + (i, j, k)) × spacing.</item>
/// <item>Storage is toroidal: the probe of world cell c lives in slot c mod counts, so when the volume scrolls only the
/// probes that wrap around change cell, and only they start again (<see cref="NeedsReset"/>).</item>
/// <item>Slots are laid out in the atlases in rows of <see cref="TilesPerRow"/> tiles by their linear index
/// x + nx (y + ny z): an irradiance tile is 8×8 texels (6×6 octahedral plus a 1-texel border), a visibility tile 16×16
/// (14×14 plus a border), so bilinear sampling never reads a neighbour.</item>
/// <item>Each frame's rays are a spherical Fibonacci set rotated by a per-frame rotation (<see cref="RayRotation"/>).</item>
/// </list>
/// </summary>
internal static class ProbeVolume
{
    /// <summary>An irradiance tile's interior and full size, in texels.</summary>
    public const int IrradianceInterior = 6, IrradianceTile = IrradianceInterior + 2;

    /// <summary>A visibility (distance) tile's interior and full size, in texels.</summary>
    public const int VisibilityInterior = 14, VisibilityTile = VisibilityInterior + 2;

    /// <summary>Probes per row of the ray texture (each probe's rays side by side).</summary>
    public const int RayProbesPerRow = 16;

    /// <summary>The most tiles in an atlas row.</summary>
    public const int MaxTilesPerRow = 256;

    /// <summary>The world cell of the volume's first probe: the anchor's cell less half the counts, so the anchor sits in the middle.</summary>
    public static ProbeCell OriginCell(Vector3 anchor, float spacing, ProbeCell counts) =>
        new(Floor(anchor.X / spacing) - counts.X / 2, Floor(anchor.Y / spacing) - counts.Y / 2, Floor(anchor.Z / spacing) - counts.Z / 2);

    /// <summary>The non-negative remainder of <paramref name="a"/> by <paramref name="n"/>.</summary>
    public static int Mod(int a, int n)
    {
        var m = a % n;
        return m < 0 ? m + n : m;
    }

    /// <summary>The storage slot of world cell <paramref name="cell"/> along an axis of <paramref name="count"/> probes.</summary>
    public static int Slot(int cell, int count) => Mod(cell, count);

    /// <summary>The world cell slot <paramref name="slot"/> holds while the volume starts at cell <paramref name="origin"/> along an axis of <paramref name="count"/> probes.</summary>
    public static int CellOf(int slot, int origin, int count) => origin + Mod(slot - origin, count);

    /// <summary>The world cell <paramref name="slot"/> holds while the volume starts at <paramref name="origin"/>.</summary>
    public static ProbeCell CellOf(ProbeCell slot, ProbeCell origin, ProbeCell counts) =>
        new(CellOf(slot.X, origin.X, counts.X), CellOf(slot.Y, origin.Y, counts.Y), CellOf(slot.Z, origin.Z, counts.Z));

    /// <summary>
    /// Whether <paramref name="slot"/>'s probe starts again this frame: the volume moved from <paramref name="previous"/>
    /// to <paramref name="origin"/> and the slot now holds another world cell (it wrapped around).
    /// </summary>
    public static bool NeedsReset(ProbeCell slot, ProbeCell previous, ProbeCell origin, ProbeCell counts) =>
        CellOf(slot, previous, counts) != CellOf(slot, origin, counts);

    /// <summary>How many slots start again when the volume moves from <paramref name="previous"/> to <paramref name="origin"/>.</summary>
    public static int ResetCount(ProbeCell previous, ProbeCell origin, ProbeCell counts)
    {
        var n = 0;
        for (var z = 0; z < counts.Z; z++)
            for (var y = 0; y < counts.Y; y++)
                for (var x = 0; x < counts.X; x++)
                    if (NeedsReset(new ProbeCell(x, y, z), previous, origin, counts)) n++;
        return n;
    }

    /// <summary>A slot's linear index: x + nx (y + ny z).</summary>
    public static int Linear(ProbeCell slot, ProbeCell counts) => slot.X + counts.X * (slot.Y + counts.Y * slot.Z);

    /// <summary>Tiles per atlas row for <paramref name="probes"/> probes: all of them up to <see cref="MaxTilesPerRow"/>.</summary>
    public static int TilesPerRow(int probes) => Math.Min(Math.Max(probes, 1), MaxTilesPerRow);

    /// <summary>An atlas's size in texels for <paramref name="probes"/> probes of <paramref name="tile"/>-texel tiles.</summary>
    public static (int Width, int Height) AtlasSize(int probes, int tile)
    {
        var row = TilesPerRow(probes);
        return (row * tile, (probes + row - 1) / row * tile);
    }

    /// <summary>The ray texture's size: each probe's rays in a row segment, <see cref="RayProbesPerRow"/> probes per row.</summary>
    public static (int Width, int Height) RayTextureSize(int probes, int rays)
    {
        var row = Math.Min(Math.Max(probes, 1), RayProbesPerRow);
        return (row * rays, (probes + row - 1) / row);
    }

    /// <summary>
    /// The texel of a tile (<paramref name="tile"/> texels on a side, a 1-texel border) whose value texel
    /// (<paramref name="x"/>, <paramref name="y"/>) holds: itself inside, and the octahedral map's mirror across the edge
    /// on the border (corners take the opposite corner), so bilinear sampling wraps around the octahedron.
    /// </summary>
    public static (int X, int Y) BorderSource(int x, int y, int tile)
    {
        var last = tile - 1;
        bool left = x == 0, right = x == last, top = y == 0, bottom = y == last;
        if ((left || right) && (top || bottom)) return (left ? last - 1 : 1, top ? last - 1 : 1);
        if (top || bottom) return (last - x, top ? 1 : last - 1);
        if (left || right) return (left ? 1 : last - 1, last - y);
        return (x, y);
    }

    /// <summary>Ray <paramref name="i"/> of <paramref name="n"/> spherical Fibonacci directions (unit, evenly spread over the sphere).</summary>
    public static Vector3 SphericalFibonacci(int i, int n)
    {
        const float goldenFraction = 0.618034f; // the golden ratio less 1
        var phi = 2f * MathF.PI * Fraction(i * goldenFraction);
        var cosTheta = 1f - (2f * i + 1f) / n;
        var sinTheta = MathF.Sqrt(Math.Clamp(1f - cosTheta * cosTheta, 0f, 1f));
        return new Vector3(MathF.Cos(phi) * sinTheta, MathF.Sin(phi) * sinTheta, cosTheta);
    }

    /// <summary>A rotation for frame <paramref name="frame"/>'s rays: a unit quaternion from the frame number hashed (deterministic, different every frame).</summary>
    public static Quaternion RayRotation(long frame)
    {
        // Three hashed numbers in 0..1 to a uniform random rotation (Shoemake 1992).
        float u1 = Hash(frame, 0), u2 = Hash(frame, 1), u3 = Hash(frame, 2);
        float a = MathF.Sqrt(1f - u1), b = MathF.Sqrt(u1);
        float t2 = 2f * MathF.PI * u2, t3 = 2f * MathF.PI * u3;
        return Quaternion.Normalize(new Quaternion(a * MathF.Sin(t2), a * MathF.Cos(t2), b * MathF.Sin(t3), b * MathF.Cos(t3)));
    }

    private static float Hash(long frame, uint salt)
    {
        var h = (ulong)frame * 0x9E3779B97F4A7C15UL + salt * 0xBF58476D1CE4E5B9UL;
        h ^= h >> 30;
        h *= 0xBF58476D1CE4E5B9UL;
        h ^= h >> 27;
        h *= 0x94D049BB133111EBUL;
        h ^= h >> 31;
        return (h >> 40) / (float)(1 << 24);
    }

    private static float Fraction(float x) => x - MathF.Floor(x);

    private static int Floor(float x) => (int)MathF.Floor(x);
}

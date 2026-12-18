using System.Numerics;

namespace Yeti.Terrains;

/// <summary>How a <see cref="TerrainData"/> stores its heights in a <c>.terrain</c> file.</summary>
public enum TerrainPrecision
{
    /// <summary>16 bits per sample over 0..<see cref="TerrainData.HeightScale"/> (steps of <c>HeightScale / 65535</c>). The default.</summary>
    Bits16,

    /// <summary>32-bit floats: exact, twice the size.</summary>
    Float32,
}

/// <summary>A rectangle of grid samples (or splat texels), both corners included. <see cref="Empty"/> has no cells.</summary>
/// <param name="MinX">The first column.</param>
/// <param name="MinZ">The first row.</param>
/// <param name="MaxX">The last column (included).</param>
/// <param name="MaxZ">The last row (included).</param>
public readonly record struct TerrainRect(int MinX, int MinZ, int MaxX, int MaxZ)
{
    /// <summary>No cells.</summary>
    public static TerrainRect Empty => new(0, 0, -1, -1);

    /// <summary>Whether the rectangle has no cells.</summary>
    public bool IsEmpty => MaxX < MinX || MaxZ < MinZ;

    /// <summary>The smallest rectangle holding both (an empty one is ignored).</summary>
    public TerrainRect Union(TerrainRect other) =>
        IsEmpty ? other : other.IsEmpty ? this
            : new(Math.Min(MinX, other.MinX), Math.Min(MinZ, other.MinZ), Math.Max(MaxX, other.MaxX), Math.Max(MaxZ, other.MaxZ));
}

/// <summary>Where a ray hit a terrain.</summary>
public struct TerrainHit
{
    /// <summary>The hit point (in the space the ray was given in).</summary>
    public Vector3 Point;

    /// <summary>The hit triangle's normal, facing up.</summary>
    public Vector3 Normal;

    /// <summary>The distance along the (normalized) ray.</summary>
    public float Distance;

    /// <summary>The terrain entity (world queries through <see cref="TerrainQueries"/>; default for <see cref="TerrainData.Raycast"/>).</summary>
    public Entity Entity;
}

/// <summary>
/// A heightfield terrain: a grid of heights over a rectangle in the XZ plane, splat weights for up to
/// <see cref="MaxLayers"/> texture layers, and the chunking that rendering, collision and editing share. Headless plain
/// data in Core, so servers sample, raycast and collide with exactly what clients draw. Saved as a compact binary
/// <c>.terrain</c> asset (<see cref="TerrainFile"/>) and referenced by a <see cref="Terrain"/> component through a
/// <see cref="TerrainAsset"/> handle.
/// </summary>
/// <remarks>
/// <para>
/// <b>Space.</b> Everything here is in the terrain's local space: sample (x, z) sits at
/// <c>(x * CellSize.X, height, z * CellSize.Y)</c>, so the terrain covers <c>0..Size.X</c> by <c>0..Size.Y</c> meters
/// and heights are local Y. The <see cref="Terrain"/> entity's world position moves it; its rotation and scale are
/// ignored. <see cref="TerrainQueries"/> answers the same questions in world space.
/// </para>
/// <para>
/// <b>Triangles.</b> Each grid cell is two triangles split along the diagonal from (x, z) to (x+1, z+1), counter-clockwise
/// seen from above. Collision, navmesh bakes, <see cref="SampleHeight"/> and <see cref="Raycast"/> all use these
/// triangles, so a character stands exactly where <see cref="SampleHeight"/> says.
/// </para>
/// <para>
/// <b>Heights</b> are meters in <c>0..HeightScale</c> (the 16-bit file range; brushes clamp to it). <b>Splat
/// weights</b> are bytes per layer on their own grid (<see cref="SplatWidth"/> by <see cref="SplatDepth"/>, by default
/// the sample grid) stretched over the same rectangle; renderers normalize them, and brushes keep each texel's sum at
/// 255.
/// </para>
/// <para>
/// <b>Changes.</b> After writing <see cref="Heights"/> or <see cref="Splat"/> directly, call
/// <see cref="MarkHeightsChanged(TerrainRect)"/> or <see cref="MarkSplatChanged(TerrainRect)"/> with the rectangle you touched: renderers re-upload
/// and physics rebuilds only the chunks it covers. <see cref="TerrainBrushes"/> does this for you. Changing
/// <see cref="Layers"/> or <see cref="HeightScale"/> needs <see cref="MarkLayersChanged"/>.
/// </para>
/// <para>Not thread-safe: change it from the main thread (or one thread at a time).</para>
/// </remarks>
public sealed class TerrainData
{
    /// <summary>The most texture layers a terrain has.</summary>
    public const int MaxLayers = 8;

    /// <summary>The most samples along a side (8193: 8192 cells).</summary>
    public const int MaxSamples = 8193;

    /// <summary>The smallest chunk, in cells per side.</summary>
    public const int MinChunkSize = 4;

    /// <summary>The largest chunk, in cells per side (its vertices must fit 16-bit indices).</summary>
    public const int MaxChunkSize = 128;

    private readonly float[] _heights;
    private readonly byte[] _splat;
    private TerrainLayer[] _layers = [];
    private readonly int[] _heightRevisions, _splatRevisions, _boundsRevisions;
    private readonly float[] _chunkMin, _chunkMax;
    private float _minHeight, _maxHeight;
    private int _rangeRevision = -1;
    private float _heightScale;
    internal float[] Scratch = [];

    /// <summary>A flat terrain (height 0, every splat texel all layer 0).</summary>
    /// <param name="samplesX">Samples along X: a multiple of <paramref name="chunkSize"/>, plus one (129, 257, 513, ...).</param>
    /// <param name="samplesZ">Samples along Z, likewise.</param>
    /// <param name="size">The covered rectangle in meters (X, Z).</param>
    /// <param name="heightScale">The highest height in meters (the 16-bit range). Default 100.</param>
    /// <param name="chunkSize">Cells per chunk side: a power of two from 4 to 128. Default 32.</param>
    /// <param name="splatWidth">Splat texels along X; 0 (the default) uses <paramref name="samplesX"/>.</param>
    /// <param name="splatDepth">Splat texels along Z; 0 (the default) uses <paramref name="samplesZ"/>.</param>
    /// <exception cref="ArgumentOutOfRangeException">A size or count is out of range, or the samples don't divide into chunks.</exception>
    public TerrainData(int samplesX, int samplesZ, Vector2 size, float heightScale = 100f, int chunkSize = 32, int splatWidth = 0, int splatDepth = 0)
    {
        Validate(samplesX, samplesZ, size, heightScale, chunkSize, ref splatWidth, ref splatDepth, samplesX, samplesZ);
        SamplesX = samplesX;
        SamplesZ = samplesZ;
        Size = size;
        _heightScale = heightScale;
        ChunkSize = chunkSize;
        SplatWidth = splatWidth;
        SplatDepth = splatDepth;
        _heights = new float[samplesX * samplesZ];
        _splat = new byte[splatWidth * splatDepth * MaxLayers];
        for (var i = 0; i < splatWidth * splatDepth; i++) _splat[i * 4] = 255; // plane 0, layer 0
        var chunks = ChunksX * ChunksZ;
        _heightRevisions = new int[chunks];
        _splatRevisions = new int[chunks];
        _boundsRevisions = new int[chunks];
        Array.Fill(_boundsRevisions, -1);
        _chunkMin = new float[chunks];
        _chunkMax = new float[chunks];
    }

    /// <summary>
    /// The resolution for a terrain of <paramref name="cells"/> cells per side (rounded up to whole chunks): samples =
    /// cells + 1.
    /// </summary>
    public static int SamplesFor(int cells, int chunkSize = 32) => (Math.Max(1, (cells + chunkSize - 1) / chunkSize) * chunkSize) + 1;

    internal static void Validate(int samplesX, int samplesZ, Vector2 size, float heightScale, int chunkSize, ref int splatWidth, ref int splatDepth,
        int defaultSplatX, int defaultSplatZ)
    {
        if (chunkSize < MinChunkSize || chunkSize > MaxChunkSize || (chunkSize & (chunkSize - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(chunkSize), chunkSize, $"The chunk size must be a power of two from {MinChunkSize} to {MaxChunkSize}.");
        if (samplesX < chunkSize + 1 || samplesZ < chunkSize + 1 || samplesX > MaxSamples || samplesZ > MaxSamples
            || (samplesX - 1) % chunkSize != 0 || (samplesZ - 1) % chunkSize != 0)
            throw new ArgumentOutOfRangeException(nameof(samplesX), $"{samplesX}x{samplesZ} samples: each side must be a multiple of the chunk size ({chunkSize}) plus one, up to {MaxSamples}.");
        if (!(size.X > 0) || !(size.Y > 0) || !float.IsFinite(size.X) || !float.IsFinite(size.Y))
            throw new ArgumentOutOfRangeException(nameof(size), size, "The size must be positive and finite.");
        if (!(heightScale > 0) || !float.IsFinite(heightScale))
            throw new ArgumentOutOfRangeException(nameof(heightScale), heightScale, "The height scale must be positive and finite.");
        if (splatWidth == 0) splatWidth = defaultSplatX;
        if (splatDepth == 0) splatDepth = defaultSplatZ;
        if (splatWidth < 2 || splatDepth < 2 || splatWidth > MaxSamples || splatDepth > MaxSamples)
            throw new ArgumentOutOfRangeException(nameof(splatWidth), $"The splat map must be 2..{MaxSamples} texels a side, not {splatWidth}x{splatDepth}.");
    }

    /// <summary>Samples along X.</summary>
    public int SamplesX { get; }

    /// <summary>Samples along Z.</summary>
    public int SamplesZ { get; }

    /// <summary>The covered rectangle in meters: X along X, Y along Z.</summary>
    public Vector2 Size { get; }

    /// <summary>Meters between neighbouring samples (X, Z).</summary>
    public Vector2 CellSize => new(Size.X / (SamplesX - 1), Size.Y / (SamplesZ - 1));

    /// <summary>
    /// The highest height in meters: heights live in 0..HeightScale (the 16-bit file range; brushes and PNG import use it).
    /// Changing it doesn't rescale the heights; call <see cref="MarkLayersChanged"/> after.
    /// </summary>
    public float HeightScale
    {
        get => _heightScale;
        set
        {
            if (!(value > 0) || !float.IsFinite(value)) throw new ArgumentOutOfRangeException(nameof(value), value, "The height scale must be positive and finite.");
            _heightScale = value;
        }
    }

    /// <summary>Cells per chunk side.</summary>
    public int ChunkSize { get; }

    /// <summary>Chunks along X.</summary>
    public int ChunksX => (SamplesX - 1) / ChunkSize;

    /// <summary>Chunks along Z.</summary>
    public int ChunksZ => (SamplesZ - 1) / ChunkSize;

    /// <summary>A chunk's size in meters (X, Z).</summary>
    public Vector2 ChunkWorldSize => CellSize * ChunkSize;

    /// <summary>Splat texels along X.</summary>
    public int SplatWidth { get; }

    /// <summary>Splat texels along Z.</summary>
    public int SplatDepth { get; }

    /// <summary>How the file stores heights. Default <see cref="TerrainPrecision.Bits16"/>.</summary>
    public TerrainPrecision Precision { get; set; }

    /// <summary>
    /// How sharply layers blend where they meet, using each texture's brightness as a height (0 blends linearly). Default
    /// 0.2. Call <see cref="MarkLayersChanged"/> after changing it.
    /// </summary>
    public float BlendSharpness { get; set; } = 0.2f;

    /// <summary>The texture layers, bottom first (at most <see cref="MaxLayers"/>). Call <see cref="MarkLayersChanged"/> after editing one in place.</summary>
    /// <exception cref="ArgumentException">More than <see cref="MaxLayers"/> layers.</exception>
    public TerrainLayer[] Layers
    {
        get => _layers;
        set
        {
            value ??= [];
            if (value.Length > MaxLayers) throw new ArgumentException($"A terrain has at most {MaxLayers} layers.", nameof(value));
            _layers = value;
            MarkLayersChanged();
        }
    }

    /// <summary>The heights in meters, row by row (index <c>z * SamplesX + x</c>). Call <see cref="MarkHeightsChanged(TerrainRect)"/> after writing.</summary>
    public Span<float> Heights => _heights;

    /// <summary>
    /// The splat weights: two planes of RGBA texels, layers 0..3 then 4..7 (index
    /// <c>plane * SplatWidth * SplatDepth * 4 + (z * SplatWidth + x) * 4 + layer % 4</c>). Call <see cref="MarkSplatChanged(TerrainRect)"/> after writing.
    /// </summary>
    public Span<byte> Splat => _splat;

    /// <summary>Bumped by every change (heights, splat or layers).</summary>
    public int Revision { get; private set; }

    /// <summary>Bumped by every height change.</summary>
    public int HeightRevision { get; private set; }

    /// <summary>Bumped by every splat change.</summary>
    public int SplatRevision { get; private set; }

    /// <summary>Bumped by <see cref="MarkLayersChanged"/> (and replacing <see cref="Layers"/>).</summary>
    public int LayersRevision { get; private set; }

    /// <summary>The height of sample (<paramref name="x"/>, <paramref name="z"/>), clamped to the grid.</summary>
    public float GetHeight(int x, int z) =>
        _heights[Math.Clamp(z, 0, SamplesZ - 1) * SamplesX + Math.Clamp(x, 0, SamplesX - 1)];

    /// <summary>Sets one sample's height (not clamped). Call <see cref="MarkHeightsChanged(TerrainRect)"/> after a batch of these.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The sample is outside the grid.</exception>
    public void SetHeight(int x, int z, float height)
    {
        if ((uint)x >= (uint)SamplesX || (uint)z >= (uint)SamplesZ) throw new ArgumentOutOfRangeException(nameof(x), $"Sample ({x}, {z}) is outside the {SamplesX}x{SamplesZ} grid.");
        _heights[z * SamplesX + x] = height;
    }

    /// <summary>The weight (0..255) of <paramref name="layer"/> at splat texel (<paramref name="x"/>, <paramref name="z"/>), clamped to the map.</summary>
    public byte GetWeight(int x, int z, int layer)
    {
        x = Math.Clamp(x, 0, SplatWidth - 1);
        z = Math.Clamp(z, 0, SplatDepth - 1);
        return _splat[SplatIndex(x, z, layer)];
    }

    /// <summary>Sets one weight (not normalized). Call <see cref="MarkSplatChanged(TerrainRect)"/> after a batch of these.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The texel or layer is out of range.</exception>
    public void SetWeight(int x, int z, int layer, byte weight)
    {
        if ((uint)x >= (uint)SplatWidth || (uint)z >= (uint)SplatDepth || (uint)layer >= MaxLayers)
            throw new ArgumentOutOfRangeException(nameof(x), $"Splat texel ({x}, {z}) layer {layer} is out of range.");
        _splat[SplatIndex(x, z, layer)] = weight;
    }

    internal int SplatIndex(int x, int z, int layer) => (layer >> 2) * SplatWidth * SplatDepth * 4 + (z * SplatWidth + x) * 4 + (layer & 3);

    /// <summary>
    /// The layer weights at local point (<paramref name="x"/>, <paramref name="z"/>), blended bilinearly between splat
    /// texels as the renderer shows them (not normalized; 0..255 each), into <paramref name="weights"/> (one per layer, at
    /// most <see cref="MaxLayers"/>). Points outside are clamped to the edge. Returns how many were written. Allocates nothing.
    /// </summary>
    public int SampleWeights(float x, float z, Span<float> weights)
    {
        var count = Math.Min(Math.Min(_layers.Length, MaxLayers), weights.Length);
        var gx = Math.Clamp(float.IsFinite(x) ? x / Size.X * (SplatWidth - 1) : 0f, 0f, SplatWidth - 1);
        var gz = Math.Clamp(float.IsFinite(z) ? z / Size.Y * (SplatDepth - 1) : 0f, 0f, SplatDepth - 1);
        var ix = Math.Min((int)gx, SplatWidth - 2);
        var iz = Math.Min((int)gz, SplatDepth - 2);
        float fx = gx - ix, fz = gz - iz;
        for (var l = 0; l < count; l++)
        {
            float w00 = _splat[SplatIndex(ix, iz, l)], w10 = _splat[SplatIndex(ix + 1, iz, l)];
            float w01 = _splat[SplatIndex(ix, iz + 1, l)], w11 = _splat[SplatIndex(ix + 1, iz + 1, l)];
            weights[l] = (w00 * (1 - fx) + w10 * fx) * (1 - fz) + (w01 * (1 - fx) + w11 * fx) * fz;
        }
        return count;
    }

    /// <summary>The most-weighted layer at local point (<paramref name="x"/>, <paramref name="z"/>), or -1 if the terrain has no layers.</summary>
    public int DominantLayer(float x, float z)
    {
        Span<float> weights = stackalloc float[MaxLayers];
        var n = SampleWeights(x, z, weights);
        var best = -1;
        var bestWeight = -1f;
        for (var l = 0; l < n; l++)
            if (weights[l] > bestWeight) (best, bestWeight) = (l, weights[l]);
        return best;
    }

    /// <summary>
    /// The <see cref="TerrainLayer.Surface"/> of the most-weighted layer at local point (<paramref name="x"/>,
    /// <paramref name="z"/>); <see cref="Surfaces.SurfaceMaterial.None"/> without layers.
    /// </summary>
    public Surfaces.SurfaceMaterial SurfaceAt(float x, float z)
    {
        var layer = DominantLayer(x, z);
        return layer >= 0 ? _layers[layer].Surface : default;
    }

    /// <summary>The planes the layers need: 1 for up to 4 layers, else 2.</summary>
    internal int SplatPlanes => _layers.Length > 4 ? 2 : 1;

    /// <summary>Records a change to the samples in <paramref name="rect"/> (corners included; clipped to the grid).</summary>
    public void MarkHeightsChanged(TerrainRect rect)
    {
        if (rect.IsEmpty) return;
        var n = ChunkSize;
        int cx0 = Math.Max(0, (rect.MinX - 1) / n), cx1 = Math.Min(ChunksX - 1, Math.Max(0, rect.MaxX) / n);
        int cz0 = Math.Max(0, (rect.MinZ - 1) / n), cz1 = Math.Min(ChunksZ - 1, Math.Max(0, rect.MaxZ) / n);
        if (rect.MinX <= 0) cx0 = 0;
        if (rect.MinZ <= 0) cz0 = 0;
        HeightRevision++;
        Revision++;
        for (var cz = cz0; cz <= cz1; cz++)
            for (var cx = cx0; cx <= cx1; cx++)
                _heightRevisions[cz * ChunksX + cx] = HeightRevision;
    }

    /// <summary>Records that every height changed.</summary>
    public void MarkHeightsChanged() => MarkHeightsChanged(new TerrainRect(0, 0, SamplesX - 1, SamplesZ - 1));

    /// <summary>Records a change to the splat texels in <paramref name="rect"/> (corners included).</summary>
    public void MarkSplatChanged(TerrainRect rect)
    {
        if (rect.IsEmpty) return;
        // Splat texel a sits at sample coordinate a * (SamplesX - 1) / (SplatWidth - 1); one texel of margin for filtering.
        var sx = (SamplesX - 1) / (float)(SplatWidth - 1);
        var sz = (SamplesZ - 1) / (float)(SplatDepth - 1);
        var n = ChunkSize;
        int cx0 = Math.Clamp((int)MathF.Floor((rect.MinX - 1) * sx / n), 0, ChunksX - 1), cx1 = Math.Clamp((int)MathF.Floor((rect.MaxX + 1) * sx / n), 0, ChunksX - 1);
        int cz0 = Math.Clamp((int)MathF.Floor((rect.MinZ - 1) * sz / n), 0, ChunksZ - 1), cz1 = Math.Clamp((int)MathF.Floor((rect.MaxZ + 1) * sz / n), 0, ChunksZ - 1);
        SplatRevision++;
        Revision++;
        for (var cz = cz0; cz <= cz1; cz++)
            for (var cx = cx0; cx <= cx1; cx++)
                _splatRevisions[cz * ChunksX + cx] = SplatRevision;
    }

    /// <summary>Records that every splat texel changed.</summary>
    public void MarkSplatChanged() => MarkSplatChanged(new TerrainRect(0, 0, SplatWidth - 1, SplatDepth - 1));

    /// <summary>Records a change to <see cref="Layers"/>, <see cref="HeightScale"/> or <see cref="BlendSharpness"/>.</summary>
    public void MarkLayersChanged()
    {
        LayersRevision++;
        Revision++;
    }

    /// <summary>The <see cref="HeightRevision"/> at which chunk (<paramref name="chunkX"/>, <paramref name="chunkZ"/>)'s heights last changed (0: never).</summary>
    public int GetChunkHeightRevision(int chunkX, int chunkZ) => _heightRevisions[chunkZ * ChunksX + chunkX];

    /// <summary>The <see cref="SplatRevision"/> at which the chunk's splat last changed (0: never).</summary>
    public int GetChunkSplatRevision(int chunkX, int chunkZ) => _splatRevisions[chunkZ * ChunksX + chunkX];

    /// <summary>The lowest and highest height of a chunk's samples (cached until its heights change).</summary>
    public void GetChunkHeightRange(int chunkX, int chunkZ, out float min, out float max)
    {
        var c = chunkZ * ChunksX + chunkX;
        if (_boundsRevisions[c] != _heightRevisions[c])
        {
            var n = ChunkSize;
            float lo = float.MaxValue, hi = float.MinValue;
            for (var z = chunkZ * n; z <= chunkZ * n + n; z++)
            {
                var row = _heights.AsSpan(z * SamplesX + chunkX * n, n + 1);
                foreach (var h in row)
                {
                    if (h < lo) lo = h;
                    if (h > hi) hi = h;
                }
            }
            _chunkMin[c] = lo;
            _chunkMax[c] = hi;
            _boundsRevisions[c] = _heightRevisions[c];
        }
        min = _chunkMin[c];
        max = _chunkMax[c];
    }

    /// <summary>The lowest and highest height anywhere (cached until heights change).</summary>
    public void GetHeightRange(out float min, out float max)
    {
        if (_rangeRevision != HeightRevision)
        {
            float lo = float.MaxValue, hi = float.MinValue;
            for (var cz = 0; cz < ChunksZ; cz++)
                for (var cx = 0; cx < ChunksX; cx++)
                {
                    GetChunkHeightRange(cx, cz, out var a, out var b);
                    lo = MathF.Min(lo, a);
                    hi = MathF.Max(hi, b);
                }
            (_minHeight, _maxHeight, _rangeRevision) = (lo, hi, HeightRevision);
        }
        min = _minHeight;
        max = _maxHeight;
    }

    /// <summary>The local position of sample (<paramref name="x"/>, <paramref name="z"/>), height included.</summary>
    public Vector3 SamplePosition(int x, int z)
    {
        var cell = CellSize;
        return new Vector3(x * cell.X, GetHeight(x, z), z * cell.Y);
    }

    /// <summary>
    /// The height at local point (<paramref name="x"/>, <paramref name="z"/>) on the terrain's triangles (the collision
    /// surface). Points outside the rectangle are clamped to its edge.
    /// </summary>
    public float SampleHeight(float x, float z)
    {
        Locate(x, z, out var ix, out var iz, out var fx, out var fz);
        var h00 = _heights[iz * SamplesX + ix];
        var h10 = _heights[iz * SamplesX + ix + 1];
        var h01 = _heights[(iz + 1) * SamplesX + ix];
        var h11 = _heights[(iz + 1) * SamplesX + ix + 1];
        // Triangles (00, 01, 11) where fz >= fx, and (00, 11, 10) below that diagonal.
        return fz >= fx
            ? h00 + fz * (h01 - h00) + fx * (h11 - h01)
            : h00 + fx * (h10 - h00) + fz * (h11 - h10);
    }

    /// <summary>
    /// The smooth surface normal at local point (<paramref name="x"/>, <paramref name="z"/>): per-sample normals from
    /// central differences, blended bilinearly (what renderers shade with). Points outside are clamped to the edge.
    /// </summary>
    public Vector3 SampleNormal(float x, float z)
    {
        Locate(x, z, out var ix, out var iz, out var fx, out var fz);
        var n = Vector3.Lerp(
            Vector3.Lerp(GridNormal(ix, iz), GridNormal(ix + 1, iz), fx),
            Vector3.Lerp(GridNormal(ix, iz + 1), GridNormal(ix + 1, iz + 1), fx), fz);
        return Vector3.Normalize(n);
    }

    /// <summary>The normal at sample (<paramref name="x"/>, <paramref name="z"/>), from central differences (one-sided at the edges).</summary>
    public Vector3 GridNormal(int x, int z)
    {
        var cell = CellSize;
        int x0 = Math.Max(x - 1, 0), x1 = Math.Min(x + 1, SamplesX - 1);
        int z0 = Math.Max(z - 1, 0), z1 = Math.Min(z + 1, SamplesZ - 1);
        var dx = (GetHeight(x1, z) - GetHeight(x0, z)) / ((x1 - x0) * cell.X);
        var dz = (GetHeight(x, z1) - GetHeight(x, z0)) / ((z1 - z0) * cell.Y);
        return Vector3.Normalize(new Vector3(-dx, 1f, -dz));
    }

    /// <summary>The cell containing a local point (clamped) and the point's position inside it (0..1).</summary>
    private void Locate(float x, float z, out int ix, out int iz, out float fx, out float fz)
    {
        var cell = CellSize;
        var gx = Math.Clamp(float.IsFinite(x) ? x / cell.X : 0f, 0f, SamplesX - 1);
        var gz = Math.Clamp(float.IsFinite(z) ? z / cell.Y : 0f, 0f, SamplesZ - 1);
        ix = Math.Min((int)gx, SamplesX - 2);
        iz = Math.Min((int)gz, SamplesZ - 2);
        fx = gx - ix;
        fz = gz - iz;
    }

    /// <summary>
    /// Casts a ray in the terrain's local space against its triangles (both faces) and returns the closest hit within
    /// <paramref name="maxDistance"/>. Walks the cells under the ray, so the cost grows with the ray's length in cells,
    /// not with the terrain's size. Allocates nothing.
    /// </summary>
    /// <param name="origin">The ray's start, local.</param>
    /// <param name="direction">The ray's direction; need not be normalized.</param>
    /// <param name="maxDistance">How far to look, in meters.</param>
    /// <param name="hit">The hit (its <see cref="TerrainHit.Entity"/> is default).</param>
    public bool Raycast(Vector3 origin, Vector3 direction, float maxDistance, out TerrainHit hit)
    {
        hit = default;
        var length = direction.Length();
        if (!(length > 0) || !float.IsFinite(length) || !(maxDistance > 0) || !float.IsFinite(origin.X + origin.Y + origin.Z)) return false;
        var d = direction / length;
        GetHeightRange(out var minH, out var maxH);
        // Clip the ray to the terrain's box.
        var t0 = 0f;
        var t1 = float.IsFinite(maxDistance) ? maxDistance : 1e30f;
        if (!Slab(origin.X, d.X, 0, Size.X, ref t0, ref t1) || !Slab(origin.Y, d.Y, minH - 1e-3f, maxH + 1e-3f, ref t0, ref t1)
            || !Slab(origin.Z, d.Z, 0, Size.Y, ref t0, ref t1))
            return false;

        // 2D DDA over the cells the ray crosses between t0 and t1.
        var cell = CellSize;
        var start = origin + d * t0;
        var cx = Math.Clamp((int)(start.X / cell.X), 0, SamplesX - 2);
        var cz = Math.Clamp((int)(start.Z / cell.Y), 0, SamplesZ - 2);
        int stepX = d.X > 0 ? 1 : d.X < 0 ? -1 : 0, stepZ = d.Z > 0 ? 1 : d.Z < 0 ? -1 : 0;
        var tDeltaX = stepX != 0 ? cell.X / MathF.Abs(d.X) : float.PositiveInfinity;
        var tDeltaZ = stepZ != 0 ? cell.Y / MathF.Abs(d.Z) : float.PositiveInfinity;
        var tMaxX = stepX > 0 ? ((cx + 1) * cell.X - origin.X) / d.X : stepX < 0 ? (cx * cell.X - origin.X) / d.X : float.PositiveInfinity;
        var tMaxZ = stepZ > 0 ? ((cz + 1) * cell.Y - origin.Z) / d.Z : stepZ < 0 ? (cz * cell.Y - origin.Z) / d.Z : float.PositiveInfinity;
        var guard = 2 * (SamplesX + SamplesZ) + 4;
        while (guard-- > 0)
        {
            if (HitCell(cx, cz, origin, d, t1, ref hit)) return true;
            if (tMaxX < tMaxZ)
            {
                if (tMaxX > t1) break;
                cx += stepX;
                tMaxX += tDeltaX;
            }
            else
            {
                if (tMaxZ > t1) break;
                cz += stepZ;
                tMaxZ += tDeltaZ;
            }
            if ((uint)cx > (uint)(SamplesX - 2) || (uint)cz > (uint)(SamplesZ - 2)) break;
        }
        return false;
    }

    private static bool Slab(float o, float d, float min, float max, ref float t0, ref float t1)
    {
        if (MathF.Abs(d) < 1e-12f) return o >= min && o <= max;
        var a = (min - o) / d;
        var b = (max - o) / d;
        if (a > b) (a, b) = (b, a);
        t0 = MathF.Max(t0, a);
        t1 = MathF.Min(t1, b);
        return t0 <= t1;
    }

    private bool HitCell(int cx, int cz, Vector3 origin, Vector3 d, float maxT, ref TerrainHit hit)
    {
        var p00 = SamplePosition(cx, cz);
        var p10 = SamplePosition(cx + 1, cz);
        var p01 = SamplePosition(cx, cz + 1);
        var p11 = SamplePosition(cx + 1, cz + 1);
        var best = maxT;
        var found = false;
        if (RayTriangle(origin, d, p00, p01, p11, ref best)) { found = true; hit.Normal = Vector3.Cross(p01 - p00, p11 - p00); }
        if (RayTriangle(origin, d, p00, p11, p10, ref best)) { found = true; hit.Normal = Vector3.Cross(p11 - p00, p10 - p00); }
        if (!found) return false;
        hit.Distance = best;
        hit.Point = origin + d * best;
        hit.Normal = Vector3.Normalize(hit.Normal);
        return true;
    }

    /// <summary>Möller–Trumbore, both faces; narrows <paramref name="best"/> on a closer hit.</summary>
    private static bool RayTriangle(Vector3 o, Vector3 d, Vector3 a, Vector3 b, Vector3 c, ref float best)
    {
        var e1 = b - a;
        var e2 = c - a;
        var p = Vector3.Cross(d, e2);
        var det = Vector3.Dot(e1, p);
        if (MathF.Abs(det) < 1e-12f) return false;
        var inv = 1f / det;
        var s = o - a;
        var u = Vector3.Dot(s, p) * inv;
        if (u < -1e-6f || u > 1 + 1e-6f) return false;
        var q = Vector3.Cross(s, e1);
        var v = Vector3.Dot(d, q) * inv;
        if (v < -1e-6f || u + v > 1 + 1e-6f) return false;
        var t = Vector3.Dot(e2, q) * inv;
        if (t < 0 || t > best) return false;
        best = t;
        return true;
    }

    /// <summary>
    /// Fills <paramref name="vertices"/> and <paramref name="indices"/> with the triangles of the cells from
    /// (<paramref name="minX"/>, <paramref name="minZ"/>) to (<paramref name="maxX"/>, <paramref name="maxZ"/>) (cell
    /// corners; samples <c>minX..maxX</c>), every <paramref name="step"/> samples, in local space, counter-clockwise seen
    /// from above. For collision chunks and navmesh bakes.
    /// </summary>
    /// <returns>The vertex and index counts written.</returns>
    /// <exception cref="ArgumentException">The buffers are too small: they need <c>(cells + 1)²</c> vertices and <c>cells² × 6</c> indices.</exception>
    public (int Vertices, int Indices) GetTriangles(int minX, int minZ, int maxX, int maxZ, Span<Vector3> vertices, Span<int> indices, int step = 1)
    {
        step = Math.Max(1, step);
        minX = Math.Clamp(minX, 0, SamplesX - 1);
        maxX = Math.Clamp(maxX, minX, SamplesX - 1);
        minZ = Math.Clamp(minZ, 0, SamplesZ - 1);
        maxZ = Math.Clamp(maxZ, minZ, SamplesZ - 1);
        var nx = (maxX - minX + step - 1) / step;
        var nz = (maxZ - minZ + step - 1) / step;
        if (vertices.Length < (nx + 1) * (nz + 1) || indices.Length < nx * nz * 6)
            throw new ArgumentException($"The buffers need {(nx + 1) * (nz + 1)} vertices and {nx * nz * 6} indices.");
        var v = 0;
        for (var j = 0; j <= nz; j++)
            for (var i = 0; i <= nx; i++)
                vertices[v++] = SamplePosition(Math.Min(minX + i * step, maxX), Math.Min(minZ + j * step, maxZ));
        var k = 0;
        for (var j = 0; j < nz; j++)
            for (var i = 0; i < nx; i++)
            {
                int a = j * (nx + 1) + i, b = a + 1, c = a + nx + 1, e = c + 1;
                indices[k++] = a; indices[k++] = c; indices[k++] = e; // 00, 01, 11
                indices[k++] = a; indices[k++] = e; indices[k++] = b; // 00, 11, 10
            }
        return (v, k);
    }

    /// <summary>
    /// Copies another terrain's heights, splat weights, layers and settings into this one, and marks everything changed.
    /// </summary>
    /// <exception cref="ArgumentException">The two have different sample, splat or chunk sizes.</exception>
    public void CopyFrom(TerrainData other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (other.SamplesX != SamplesX || other.SamplesZ != SamplesZ || other.SplatWidth != SplatWidth || other.SplatDepth != SplatDepth || other.ChunkSize != ChunkSize)
            throw new ArgumentException("The terrains have different sizes.", nameof(other));
        other._heights.CopyTo(_heights, 0);
        other._splat.CopyTo(_splat, 0);
        _heightScale = other._heightScale;
        Precision = other.Precision;
        BlendSharpness = other.BlendSharpness;
        Layers = (TerrainLayer[])other._layers.Clone();
        MarkHeightsChanged();
        MarkSplatChanged();
    }

    /// <summary>A deep copy (heights, splat, layers, settings).</summary>
    public TerrainData Clone()
    {
        var copy = new TerrainData(SamplesX, SamplesZ, Size, HeightScale, ChunkSize, SplatWidth, SplatDepth)
        {
            Precision = Precision,
            BlendSharpness = BlendSharpness,
            Layers = (TerrainLayer[])_layers.Clone(),
        };
        _heights.CopyTo(copy._heights, 0);
        _splat.CopyTo(copy._splat, 0);
        return copy;
    }
}

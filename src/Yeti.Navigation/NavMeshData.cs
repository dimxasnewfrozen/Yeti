using System.Buffers.Binary;
using System.Numerics;
using DotRecast.Core;
using DotRecast.Detour;
using DotRecast.Detour.Io;
using Yeti.Assets;
using Yeti.Navigation.Internal;

namespace Yeti.Navigation;

/// <summary>
/// A baked navmesh: its tiles, the settings it was baked with and (optionally) the geometry it was baked from. Bake it
/// with <see cref="Bake"/> or <see cref="NavMesh3D.BakeAsync()"/>, save it as a <c>.navmesh</c> file with
/// <see cref="Save"/>, and load it like any asset (<see cref="NavMeshAsset"/>), so an editor bakes once and the game
/// ships the result. Put it to use with <see cref="NavMesh3D.SetData"/> or <see cref="NavMesh3D.Use"/>.
/// </summary>
/// <remarks>
/// Immutable once built, and safe to share: every <see cref="NavMesh3D"/> that uses it gets its own copy of the tiles.
/// The source geometry is what <see cref="NavObstacle"/> carving and <see cref="NavMesh3D.RebuildTiles"/> re-bake
/// tiles from; without it (<c>Save(stream, includeSource: false)</c>) the navmesh can't change at runtime.
/// </remarks>
public sealed class NavMeshData
{
    /// <summary>The file extension of saved navmeshes.</summary>
    public const string Extension = ".navmesh";

    private const int Magic = 0x56414E59; // "YNAV" little-endian
    private const int FormatVersion = 1;

    private readonly NavMeshSettings _settings;
    private readonly byte[][] _tileBytes;
    private DtMeshData[]? _prepared; // deserialized tiles the first user may take, so a fresh bake isn't decoded twice
    private TileBaker? _baker;
    private readonly object _lock = new();

    private NavMeshData(NavMeshSettings settings, Vector3 min, Vector3 max, int tilesX, int tilesZ, byte[][] tileBytes,
        DtMeshData[]? prepared, NavGeometry? source, TileBaker? baker)
    {
        _settings = settings;
        BoundsMin = min;
        BoundsMax = max;
        TilesX = tilesX;
        TilesZ = tilesZ;
        _tileBytes = tileBytes;
        _prepared = prepared;
        Source = source;
        _baker = baker;
        var polys = 0;
        if (prepared != null) foreach (var t in prepared) polys += t.header.polyCount;
        else foreach (var b in tileBytes) polys += BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(24));
        PolygonCount = polys;
    }

    /// <summary>The lower corner of the baked geometry's bounds.</summary>
    public Vector3 BoundsMin { get; }

    /// <summary>The upper corner of the baked geometry's bounds.</summary>
    public Vector3 BoundsMax { get; }

    /// <summary>The number of tiles with polygons.</summary>
    public int TileCount => _tileBytes.Length;

    /// <summary>The number of polygons, off-mesh links included.</summary>
    public int PolygonCount { get; }

    /// <summary>Whether the source geometry is included, so tiles can be re-baked at runtime (obstacles).</summary>
    public bool HasSource => Source != null;

    internal int TilesX { get; }
    internal int TilesZ { get; }
    internal NavGeometry? Source { get; }

    /// <summary>A copy of the settings it was baked with.</summary>
    public NavMeshSettings GetSettings() => _settings.Copy();

    internal NavMeshSettings Settings => _settings;

    /// <summary>
    /// Bakes a navmesh from <paramref name="geometry"/> on the calling thread (tiles bake in parallel). Any thread may
    /// call it; <see cref="NavMesh3D.BakeAsync(NavGeometry, NavMeshSettings?)"/> calls it in the background.
    /// </summary>
    /// <param name="geometry">The input; copied, so it can change afterwards.</param>
    /// <param name="settings">Bake settings; null for defaults.</param>
    /// <param name="cancel">Stops the bake (throws <see cref="OperationCanceledException"/>).</param>
    /// <exception cref="ArgumentException">The geometry has no triangles.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A setting is out of range.</exception>
    /// <exception cref="InvalidOperationException">The level needs more than <see cref="NavMeshSettings.MaxTiles"/> tiles.</exception>
    public static NavMeshData Bake(NavGeometry geometry, NavMeshSettings? settings = null, CancellationToken cancel = default)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        return BakeOwned(geometry.Copy(), (settings ?? new NavMeshSettings()).Copy(), cancel);
    }

    /// <summary>Bakes from geometry and settings this call owns (already copied).</summary>
    internal static NavMeshData BakeOwned(NavGeometry source, NavMeshSettings settings, CancellationToken cancel)
    {
        settings.Validate();
        if (!source.TryGetBounds(out var min, out var max) || source.TriangleCount == 0)
            throw new ArgumentException("The navmesh geometry has no triangles.", nameof(source));
        // Off-mesh links may reach past the triangles; keep their endpoints inside the tile grid.
        foreach (var l in source.Links)
        {
            min = Vector3.Min(min, Vector3.Min(l.Start, l.End));
            max = Vector3.Max(max, Vector3.Max(l.Start, l.End));
        }
        var baker = new TileBaker(source, settings, min, max);
        if ((long)baker.TilesX * baker.TilesZ > settings.MaxTiles)
            throw new InvalidOperationException(
                $"The level needs {(long)baker.TilesX * baker.TilesZ} navmesh tiles, more than NavMeshSettings.MaxTiles ({settings.MaxTiles}). Raise TileSize or CellSize, or MaxTiles.");
        var tiles = baker.BuildAll(cancel);
        cancel.ThrowIfCancellationRequested();
        var bytes = new byte[tiles.Count][];
        for (var i = 0; i < tiles.Count; i++) bytes[i] = TileToBytes(tiles[i]);
        return new NavMeshData(settings, min, max, baker.TilesX, baker.TilesZ, bytes, tiles.ToArray(), source, baker);
    }

    /// <summary>The tile baker for runtime rebuilds, or null without source geometry. Built on first use.</summary>
    internal TileBaker? GetBaker()
    {
        if (Source == null) return null;
        lock (_lock) return _baker ??= new TileBaker(Source, _settings, BoundsMin, BoundsMax);
    }

    /// <summary>Tiles for a new navmesh: the prepared ones the first time, freshly decoded after that.</summary>
    internal DtMeshData[] TakeTiles()
    {
        lock (_lock)
        {
            if (_prepared != null)
            {
                var p = _prepared;
                _prepared = null;
                return p;
            }
        }
        var tiles = new DtMeshData[_tileBytes.Length];
        for (var i = 0; i < tiles.Length; i++) tiles[i] = DecodeTile(_tileBytes[i], _settings.VertsPerPoly, TilesX, TilesZ);
        return tiles;
    }

    /// <summary>Writes the navmesh in the <c>.navmesh</c> format.</summary>
    /// <param name="stream">Where to write.</param>
    /// <param name="includeSource">Also write the source geometry, so obstacles can carve it after loading. Defaults to true.</param>
    public void Save(Stream stream, bool includeSource = true)
    {
        ArgumentNullException.ThrowIfNull(stream);
        using var w = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        w.Write(Magic);
        w.Write(FormatVersion);
        var s = _settings;
        w.Write(s.AgentRadius); w.Write(s.AgentHeight); w.Write(s.AgentMaxClimb); w.Write(s.AgentMaxSlope);
        w.Write(s.CellSize); w.Write(s.CellHeight); w.Write(s.TileSize); w.Write(s.MaxTiles);
        w.Write(s.RegionMinSize); w.Write(s.RegionMergeSize); w.Write(s.EdgeMaxLength); w.Write(s.EdgeMaxError);
        w.Write(s.VertsPerPoly); w.Write(s.DetailSampleDistance); w.Write(s.DetailSampleMaxError); w.Write((int)s.Partition);
        w.Write(s.FilterLowHangingObstacles); w.Write(s.FilterLedgeSpans); w.Write(s.FilterWalkableLowHeightSpans);
        foreach (var f in s.AreaFlags) w.Write(f);
        WriteVec(w, BoundsMin); WriteVec(w, BoundsMax);
        w.Write(TilesX); w.Write(TilesZ);
        w.Write(_tileBytes.Length);
        foreach (var b in _tileBytes) { w.Write(b.Length); w.Write(b); }
        var src = includeSource ? Source : null;
        w.Write(src != null);
        if (src == null) return;
        w.Write(src.VertexFloats);
        for (var i = 0; i < src.VertexFloats; i++) w.Write(src.Vertices[i]);
        w.Write(src.IndexCount);
        for (var i = 0; i < src.IndexCount; i++) w.Write(src.Indices[i]);
        w.Write(src.Links.Count);
        foreach (var l in src.Links)
        {
            WriteVec(w, l.Start); WriteVec(w, l.End); w.Write(l.Radius); w.Write(l.Bidirectional); w.Write(l.Area); w.Write(l.Flags);
        }
        w.Write(src.Volumes.Count);
        foreach (var v in src.Volumes)
        {
            w.Write(v.Verts.Length);
            foreach (var f in v.Verts) w.Write(f);
            w.Write(v.MinY); w.Write(v.MaxY); w.Write(v.Area);
        }
    }

    /// <summary>The <c>.navmesh</c> bytes (see <see cref="Save"/>).</summary>
    public byte[] ToBytes(bool includeSource = true)
    {
        using var ms = new MemoryStream();
        Save(ms, includeSource);
        return ms.ToArray();
    }

    /// <summary>Reads a <c>.navmesh</c> file's bytes.</summary>
    /// <exception cref="InvalidDataException">The bytes aren't a valid navmesh (checked before large allocations).</exception>
    public static NavMeshData Read(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        try
        {
            return ReadCore(bytes);
        }
        catch (Exception e) when (e is EndOfStreamException or IOException or IndexOutOfRangeException or ArgumentException
                                      or InvalidOperationException or OverflowException or NullReferenceException)
        {
            throw new InvalidDataException($"Not a valid {Extension} file: {e.Message}", e);
        }
    }

    /// <summary>Reads a <c>.navmesh</c> file from a stream (to its end).</summary>
    /// <exception cref="InvalidDataException">The data isn't a valid navmesh.</exception>
    public static NavMeshData Read(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return Read(ms.ToArray());
    }

    // The file may come from anywhere: every count is checked against the bytes left before anything is allocated for it,
    // and every number that indexes or sizes something is checked before Detour sees it.
    private static NavMeshData ReadCore(byte[] bytes)
    {
        using var r = new BinaryReader(new MemoryStream(bytes, writable: false));
        long Remaining() => r.BaseStream.Length - r.BaseStream.Position;
        int Count(int elementBytes, string what)
        {
            var n = r.ReadInt32();
            if (n < 0 || (long)n * elementBytes > Remaining()) throw new InvalidDataException($"Bad {what} count {n}.");
            return n;
        }
        if (r.ReadInt32() != Magic) throw new InvalidDataException($"Not a {Extension} file (bad magic).");
        var version = r.ReadInt32();
        if (version != FormatVersion) throw new InvalidDataException($"Unsupported {Extension} version {version}.");
        var s = new NavMeshSettings
        {
            AgentRadius = r.ReadSingle(), AgentHeight = r.ReadSingle(), AgentMaxClimb = r.ReadSingle(), AgentMaxSlope = r.ReadSingle(),
            CellSize = r.ReadSingle(), CellHeight = r.ReadSingle(), TileSize = r.ReadInt32(), MaxTiles = r.ReadInt32(),
            RegionMinSize = r.ReadInt32(), RegionMergeSize = r.ReadInt32(), EdgeMaxLength = r.ReadSingle(), EdgeMaxError = r.ReadSingle(),
            VertsPerPoly = r.ReadInt32(), DetailSampleDistance = r.ReadSingle(), DetailSampleMaxError = r.ReadSingle(),
            Partition = (NavPartition)r.ReadInt32(),
            FilterLowHangingObstacles = r.ReadBoolean(), FilterLedgeSpans = r.ReadBoolean(), FilterWalkableLowHeightSpans = r.ReadBoolean(),
        };
        if (!Enum.IsDefined(s.Partition)) throw new InvalidDataException("Bad partition.");
        for (var i = 0; i < NavArea.Count; i++) s.AreaFlags[i] = r.ReadUInt16();
        try { s.Validate(); }
        catch (ArgumentOutOfRangeException e) { throw new InvalidDataException($"Bad settings: {e.Message}"); }
        var min = ReadVec(r);
        var max = ReadVec(r);
        if (!NavGeometry.IsFinite(min) || !NavGeometry.IsFinite(max)) throw new InvalidDataException("Bad bounds.");
        var tilesX = r.ReadInt32();
        var tilesZ = r.ReadInt32();
        if (tilesX < 1 || tilesZ < 1 || (long)tilesX * tilesZ > s.MaxTiles) throw new InvalidDataException("Bad tile grid.");
        // The grid must be the one these bounds and settings bake to: a file can't claim a bigger one than its level.
        (int X, int Z) grid;
        try { grid = TileBaker.TileGrid(min, max, s); }
        catch (InvalidOperationException e) { throw new InvalidDataException($"Bad bounds: {e.Message}"); }
        if (grid != (tilesX, tilesZ)) throw new InvalidDataException($"The tile grid {tilesX}x{tilesZ} doesn't match the bounds ({grid.X}x{grid.Z}).");
        var tileCount = Count(4, "tile");
        if (tileCount > (long)tilesX * tilesZ) throw new InvalidDataException($"More tiles ({tileCount}) than the grid holds.");
        var tileBytes = new byte[tileCount][];
        var tiles = new DtMeshData[tileCount];
        var seen = new HashSet<(int, int)>();
        for (var i = 0; i < tileCount; i++)
        {
            var len = Count(1, "tile byte");
            tileBytes[i] = r.ReadBytes(len);
            tiles[i] = DecodeTile(tileBytes[i], s.VertsPerPoly, tilesX, tilesZ);
            if (!seen.Add((tiles[i].header.x, tiles[i].header.y))) throw new InvalidDataException("Two navmesh tiles at the same place.");
        }
        NavGeometry? source = null;
        if (r.ReadBoolean())
        {
            source = new NavGeometry();
            var vf = Count(4, "vertex");
            if (vf % 3 != 0) throw new InvalidDataException("Bad vertex count.");
            source.Vertices = new float[vf];
            for (var i = 0; i < vf; i++)
            {
                var f = r.ReadSingle();
                if (!float.IsFinite(f)) throw new InvalidDataException("Vertices must be finite.");
                source.Vertices[i] = f;
            }
            source.VertexFloats = vf;
            var ic = Count(4, "index");
            if (ic % 3 != 0) throw new InvalidDataException("Bad index count.");
            source.Indices = new int[ic];
            for (var i = 0; i < ic; i++)
            {
                var v = r.ReadInt32();
                if ((uint)v >= (uint)(vf / 3)) throw new InvalidDataException("Index out of range.");
                source.Indices[i] = v;
            }
            source.IndexCount = ic;
            var lc = Count(32, "link");
            for (var i = 0; i < lc; i++)
            {
                var l = new NavOffMeshLink(ReadVec(r), ReadVec(r))
                {
                    Radius = r.ReadSingle(), Bidirectional = r.ReadBoolean(), Area = r.ReadByte(), Flags = r.ReadUInt16(),
                };
                source.AddOffMeshLink(l);
            }
            var vc = Count(13, "volume");
            for (var i = 0; i < vc; i++)
            {
                var n = Count(4, "volume corner");
                if (n < 9 || n % 3 != 0) throw new InvalidDataException("Bad volume.");
                var verts = new float[n];
                for (var j = 0; j < n; j++) verts[j] = r.ReadSingle();
                var minY = r.ReadSingle();
                var maxY = r.ReadSingle();
                var area = r.ReadByte();
                if (area >= NavArea.Count || !float.IsFinite(minY) || !float.IsFinite(maxY) || !verts.All(float.IsFinite))
                    throw new InvalidDataException("Bad volume.");
                source.Volumes.Add(new NavGeometry.AreaVolume { Verts = verts, MinY = minY, MaxY = maxY, Area = area });
            }
        }
        if (Remaining() != 0) throw new InvalidDataException("Trailing bytes.");
        return new NavMeshData(s, min, max, tilesX, tilesZ, tileBytes, tiles, source, null);
    }

    internal static byte[] TileToBytes(DtMeshData tile)
    {
        using var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
            new DtMeshDataWriter().Write(w, tile, RcByteOrder.LITTLE_ENDIAN, false);
        return ms.ToArray();
    }

    /// <summary>Decodes one tile, refusing counts the blob can't hold and indices that point outside the tile.</summary>
    internal static DtMeshData DecodeTile(byte[] blob, int maxVertsPerPoly, int tilesX, int tilesZ)
    {
        if (blob.Length < 60) throw new InvalidDataException("Navmesh tile too short.");
        int At(int offset) => BinaryPrimitives.ReadInt32LittleEndian(blob.AsSpan(offset));
        if (At(0) != DtDetour.DT_NAVMESH_MAGIC) throw new InvalidDataException("Bad navmesh tile magic.");
        for (var off = 24; off <= 52; off += 4)
        {
            var n = At(off);
            var limit = off == 32 ? (long)blob.Length * 8 : blob.Length; // maxLinkCount isn't backed by data
            if (n < 0 || n > limit) throw new InvalidDataException($"Bad navmesh tile count {n}.");
        }
        var data = new DtMeshDataReader().Read(new RcByteBuffer(blob), maxVertsPerPoly);
        var h = data.header;
        if (h.x < 0 || h.x >= tilesX || h.y < 0 || h.y >= tilesZ || h.layer != 0) throw new InvalidDataException("Navmesh tile outside the grid.");
        if (data.verts.Length < h.vertCount * 3 || data.polys.Length < h.polyCount) throw new InvalidDataException("Truncated navmesh tile.");
        if (h.detailMeshCount > 0 && (data.detailMeshes == null || data.detailMeshes.Length < h.detailMeshCount
            || (data.detailVerts?.Length ?? 0) < h.detailVertCount * 3 || (data.detailTris?.Length ?? 0) < h.detailTriCount * 4))
            throw new InvalidDataException("Truncated navmesh detail mesh.");
        if (h.offMeshBase < 0 || h.offMeshBase > h.polyCount) throw new InvalidDataException("Bad navmesh off-mesh base.");
        foreach (var f in data.verts) if (!float.IsFinite(f)) throw new InvalidDataException("Navmesh vertices must be finite.");
        if (data.detailVerts != null) foreach (var f in data.detailVerts) if (!float.IsFinite(f)) throw new InvalidDataException("Navmesh vertices must be finite.");
        for (var i = 0; i < h.polyCount; i++)
        {
            var p = data.polys[i];
            if (p.vertCount < 2 || p.vertCount > maxVertsPerPoly) throw new InvalidDataException("Bad navmesh polygon.");
            for (var j = 0; j < p.vertCount; j++)
            {
                if ((uint)p.verts[j] >= (uint)h.vertCount) throw new InvalidDataException("Navmesh polygon vertex out of range.");
                // An internal neighbour is its polygon's index + 1 within this tile (0: none; external links are flagged).
                var nei = p.neis[j];
                if (nei != 0 && (nei & DtDetour.DT_EXT_LINK) == 0 && (nei < 0 || nei > h.polyCount))
                    throw new InvalidDataException("Navmesh polygon neighbour out of range.");
            }
            if (p.GetPolyType() == DtPolyTypes.DT_POLYTYPE_GROUND && data.detailMeshes != null && i < h.detailMeshCount)
            {
                var d = data.detailMeshes[i];
                if (d.vertBase < 0 || d.vertBase + d.vertCount > h.detailVertCount || d.triBase < 0 || d.triBase + d.triCount > h.detailTriCount)
                    throw new InvalidDataException("Navmesh detail mesh out of range.");
                for (var t = 0; t < d.triCount; t++)
                    for (var k = 0; k < 3; k++)
                        if (data.detailTris![(d.triBase + t) * 4 + k] >= p.vertCount + d.vertCount)
                            throw new InvalidDataException("Navmesh detail triangle out of range.");
            }
        }
        if (data.offMeshCons != null)
            foreach (var c in data.offMeshCons)
                if (c != null && (uint)c.poly >= (uint)h.polyCount) throw new InvalidDataException("Navmesh link polygon out of range.");
        // The bounding-volume tree: leaves name polygons, internal nodes skip ahead (escape index) within the tree.
        if (h.bvNodeCount > 0)
        {
            if (data.bvTree == null || data.bvTree.Length < h.bvNodeCount) throw new InvalidDataException("Truncated navmesh BV tree.");
            for (var n = 0; n < h.bvNodeCount; n++)
            {
                var i = data.bvTree[n].i;
                if (i >= 0 ? i >= h.polyCount : (long)n - i > h.bvNodeCount) throw new InvalidDataException("Navmesh BV tree node out of range.");
            }
        }
        return data;
    }

    private static void WriteVec(BinaryWriter w, Vector3 v) { w.Write(v.X); w.Write(v.Y); w.Write(v.Z); }

    private static Vector3 ReadVec(BinaryReader r) => new(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
}

/// <summary>
/// A handle to a <c>.navmesh</c> file (<see cref="NavMeshData"/>), loaded through the <see cref="AssetServer"/>.
/// <see cref="NavigationPlugin"/> registers the loader. Hand it to <see cref="NavMesh3D.Use"/>; scenes and data assets
/// can hold it as a path. <c>default</c> is invalid.
/// </summary>
public readonly record struct NavMeshAsset : IAssetHandle<NavMeshAsset>
{
    internal NavMeshAsset(int id) => Id = id;

    /// <summary>The asset's <see cref="AssetServer"/> id: 1-based, 0 means invalid.</summary>
    public int Id { get; }

    /// <summary>True if the handle came from a load (the navmesh may not be loaded yet).</summary>
    public bool IsValid => Id > 0;

    /// <inheritdoc />
    public int AssetId => Id;

    /// <inheritdoc />
    public static Type AssetType => typeof(NavMeshData);

    /// <inheritdoc />
    public static NavMeshAsset FromAssetId(int id) => new(id);

    /// <summary>Starts loading the navmesh at <paramref name="path"/> in the background. Adds a reference.</summary>
    public static NavMeshAsset Load(AssetServer assets, string path)
    {
        ArgumentNullException.ThrowIfNull(assets);
        return new NavMeshAsset(assets.Load<NavMeshData>(path));
    }

    /// <summary>Loads the navmesh at <paramref name="path"/> now. Adds a reference.</summary>
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    /// <exception cref="InvalidDataException">The file isn't a valid navmesh.</exception>
    public static NavMeshAsset LoadNow(AssetServer assets, string path)
    {
        ArgumentNullException.ThrowIfNull(assets);
        return new NavMeshAsset(assets.LoadNow<NavMeshData>(path));
    }
}

/// <summary>Loads <c>.navmesh</c> files on a worker thread.</summary>
internal sealed class NavMeshDataLoader : IAssetLoader<NavMeshData>
{
    public IReadOnlyList<string> Extensions { get; } = [NavMeshData.Extension];

    public NavMeshData? LoadOnWorker(AssetLoadContext context)
    {
        var data = NavMeshData.Read(context.ReadAllBytes());
        data.GetBaker(); // build the chunky source mesh here, not on the main thread at the first obstacle
        return data;
    }
}

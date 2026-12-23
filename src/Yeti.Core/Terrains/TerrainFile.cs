using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Numerics;
using System.Text;
using Yeti.Assets;

namespace Yeti.Terrains;

/// <summary>
/// The binary <c>.terrain</c> format: a small header (sizes, settings, layers) and one Deflate-compressed block with the
/// heights (16-bit or float, delta-coded per row) and the splat planes the layers need. Little-endian, versioned, and
/// checked before anything is allocated.
/// </summary>
/// <remarks>
/// <code>
/// "YTER" u16 version(3) u16 flags(bit 0: float heights)
/// i32 samplesX, samplesZ, chunkSize, splatWidth, splatDepth
/// f32 sizeX, sizeZ, heightScale, blendSharpness
/// u8 layerCount, per layer: str texture, str normalMap (u16 length + UTF-8), f32 tiling, u8 r g b a, u8 flags(bit 0 triplanar),
///   u16 surface material (version 2+; version 1 files load with none),
///   f32 anti-tiling (version 3+; older files load with <see cref="TerrainLayer.DefaultAntiTiling"/>), material path (version 4; only written when a layer has one)
/// deflate: heights row by row (u16 deltas, or f32), then planes × splatWidth × splatDepth × 4 bytes
/// </code>
/// A 257 × 257 terrain with 4 layers takes about 100–200 KB.
/// </remarks>
public static class TerrainFile
{
    /// <summary>The current format version; files up to it load.</summary>
    public const int Version = 4;

    /// <summary>
    /// The default most samples (and splat texels) per side <see cref="Read"/> and the asset loader accept: 4097, a
    /// 4096-cell side (about 200 MB of heights and splat once loaded). Raise it per call, or through
    /// <see cref="AssetConfig.MaxTerrainSamples"/>, up to <see cref="TerrainData.MaxSamples"/> for terrains you trust.
    /// </summary>
    public const int DefaultMaxLoadSamples = 4097;

    /// <summary>
    /// Deflate expands at most about 1032 : 1 (258-byte matches coded in about 2 bits), so a payload shorter than its
    /// decoded size divided by this can't be valid. A little above the bound, so no real file is refused.
    /// </summary>
    private const long MaxDeflateRatio = 1040;

    private static ReadOnlySpan<byte> Magic => "YTER"u8;

    /// <summary>Writes <paramref name="data"/> to <paramref name="stream"/> (left open).</summary>
    public static void Write(TerrainData data, Stream stream)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(stream);
        using var w = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        w.Write(Magic);
        var materials = data.Layers.Any(static l => !string.IsNullOrEmpty(l.Material));
        w.Write((ushort)(materials ? Version : Version - 1)); // version 4 only adds the layers' materials, so files without one stay readable by older builds
        var floats = data.Precision == TerrainPrecision.Float32;
        w.Write((ushort)(floats ? 1 : 0));
        w.Write(data.SamplesX);
        w.Write(data.SamplesZ);
        w.Write(data.ChunkSize);
        w.Write(data.SplatWidth);
        w.Write(data.SplatDepth);
        w.Write(data.Size.X);
        w.Write(data.Size.Y);
        w.Write(data.HeightScale);
        w.Write(data.BlendSharpness);
        var layers = data.Layers;
        w.Write((byte)layers.Length);
        foreach (var l in layers)
        {
            WriteString(w, l.Texture);
            WriteString(w, l.NormalMap);
            w.Write(l.Tiling);
            w.Write(l.Tint.R);
            w.Write(l.Tint.G);
            w.Write(l.Tint.B);
            w.Write(l.Tint.A);
            w.Write((byte)(l.Triplanar ? 1 : 0));
            w.Write(l.Surface.Id); // version 2
            w.Write(l.AntiTiling); // version 3
            if (materials) WriteString(w, l.Material);
        }
        w.Flush();

        using var deflate = new DeflateStream(stream, CompressionLevel.Optimal, leaveOpen: true);
        var heights = data.Heights;
        var row = new byte[data.SamplesX * (floats ? 4 : 2)];
        var scale = 65535f / data.HeightScale;
        for (var z = 0; z < data.SamplesZ; z++)
        {
            var line = heights.Slice(z * data.SamplesX, data.SamplesX);
            ushort previous = 0;
            for (var x = 0; x < line.Length; x++)
            {
                if (floats)
                {
                    BinaryPrimitives.WriteSingleLittleEndian(row.AsSpan(x * 4), line[x]);
                    continue;
                }
                var q = (ushort)Math.Clamp((int)MathF.Round(line[x] * scale), 0, 65535);
                BinaryPrimitives.WriteUInt16LittleEndian(row.AsSpan(x * 2), (ushort)(q - previous)); // deltas compress well
                previous = q;
            }
            deflate.Write(row);
        }
        deflate.Write(data.Splat[..(data.SplatPlanes * data.SplatWidth * data.SplatDepth * 4)]);
    }

    /// <summary>Reads a terrain from <paramref name="stream"/>.</summary>
    /// <param name="stream">The file.</param>
    /// <param name="name">The file's name, for messages.</param>
    /// <param name="maxSamples">The most samples (or splat texels) per side accepted; at most <see cref="TerrainData.MaxSamples"/>.
    /// Default <see cref="DefaultMaxLoadSamples"/>.</param>
    /// <remarks>
    /// Nothing large is allocated until the header is checked and the remaining stream is long enough to hold the
    /// compressed heights and splat the header declares (a non-seekable stream is buffered first), so a crafted
    /// header can't make the reader allocate hundreds of megabytes before failing.
    /// </remarks>
    /// <exception cref="InvalidDataException">Not a terrain file, a newer version, out-of-range sizes, or truncated data.</exception>
    public static TerrainData Read(Stream stream, string name = "terrain", int maxSamples = DefaultMaxLoadSamples)
    {
        ArgumentNullException.ThrowIfNull(stream);
        try
        {
            using var r = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
            if (!r.ReadBytes(4).AsSpan().SequenceEqual(Magic)) throw new InvalidDataException($"{name} isn't a Yeti terrain file.");
            var version = r.ReadUInt16();
            if (version is 0 or > Version) throw new InvalidDataException($"{name} is terrain format version {version}; this build reads up to {Version}.");
            var floats = (r.ReadUInt16() & 1) != 0;
            int sx = r.ReadInt32(), sz = r.ReadInt32(), chunk = r.ReadInt32(), splatX = r.ReadInt32(), splatZ = r.ReadInt32();
            var size = new Vector2(r.ReadSingle(), r.ReadSingle());
            var heightScale = r.ReadSingle();
            var sharpness = r.ReadSingle();
            maxSamples = Math.Min(maxSamples, TerrainData.MaxSamples);
            if (sx > maxSamples || sz > maxSamples || splatX > maxSamples || splatZ > maxSamples || splatX < 2 || splatZ < 2)
                throw new InvalidDataException($"{name}: {sx}x{sz} samples and a {splatX}x{splatZ} splat map are out of range (at most {maxSamples} a side).");
            try
            {
                TerrainData.Validate(sx, sz, size, heightScale, chunk, ref splatX, ref splatZ, sx, sz);
            }
            catch (ArgumentOutOfRangeException e)
            {
                throw new InvalidDataException($"{name}: {e.Message}");
            }
            var layerCount = r.ReadByte();
            if (layerCount > TerrainData.MaxLayers) throw new InvalidDataException($"{name} has {layerCount} layers; at most {TerrainData.MaxLayers}.");
            var layers = new TerrainLayer[layerCount];
            for (var i = 0; i < layerCount; i++)
            {
                layers[i] = new TerrainLayer
                {
                    Texture = ReadString(r),
                    NormalMap = ReadString(r),
                    Tiling = r.ReadSingle(),
                    Tint = new Color(r.ReadByte(), r.ReadByte(), r.ReadByte(), r.ReadByte()),
                    Triplanar = (r.ReadByte() & 1) != 0,
                };
                if (version >= 2) layers[i].Surface = new Surfaces.SurfaceMaterial(r.ReadUInt16());
                if (version >= 3) layers[i].AntiTiling = r.ReadSingle();
                if (version >= 4) layers[i].Material = ReadString(r);
                if (!float.IsFinite(layers[i].AntiTiling)) layers[i].AntiTiling = TerrainLayer.DefaultAntiTiling;
                if (!(layers[i].Tiling > 0) || !float.IsFinite(layers[i].Tiling)) layers[i].Tiling = 4f;
            }

            // The payload must be long enough for what the header declares before the arrays are allocated.
            var decoded = (long)sx * sz * (floats ? 4 : 2) + (long)(layerCount > 4 ? 2 : 1) * splatX * splatZ * 4;
            if (!stream.CanSeek)
            {
                var buffered = new MemoryStream();
                stream.CopyTo(buffered);
                buffered.Position = 0;
                stream = buffered;
            }
            var remaining = stream.Length - stream.Position;
            if (remaining * MaxDeflateRatio < decoded)
                throw new InvalidDataException($"{name} is truncated: {remaining} bytes can't hold the {decoded} bytes of heights and splat its header declares.");

            var data = new TerrainData(sx, sz, size, heightScale, chunk, splatX, splatZ)
            {
                Precision = floats ? TerrainPrecision.Float32 : TerrainPrecision.Bits16,
                BlendSharpness = float.IsFinite(sharpness) ? sharpness : 0.2f,
            };
            data.Layers = layers;
            using var deflate = new DeflateStream(stream, CompressionMode.Decompress, leaveOpen: true);
            var row = new byte[sx * (floats ? 4 : 2)];
            var heights = data.Heights;
            var scale = heightScale / 65535f;
            for (var z = 0; z < sz; z++)
            {
                deflate.ReadExactly(row);
                var line = heights.Slice(z * sx, sx);
                ushort value = 0;
                for (var x = 0; x < sx; x++)
                {
                    if (floats)
                    {
                        var h = BinaryPrimitives.ReadSingleLittleEndian(row.AsSpan(x * 4));
                        line[x] = float.IsFinite(h) ? h : 0f;
                        continue;
                    }
                    value += BinaryPrimitives.ReadUInt16LittleEndian(row.AsSpan(x * 2));
                    line[x] = value * scale;
                }
            }
            var planes = data.SplatPlanes;
            deflate.ReadExactly(data.Splat[..(planes * splatX * splatZ * 4)]);
            if (planes == 1) data.Splat[(splatX * splatZ * 4)..].Clear();
            data.MarkHeightsChanged();
            data.MarkSplatChanged();
            return data;
        }
        catch (EndOfStreamException e)
        {
            throw new InvalidDataException($"{name} is truncated.", e);
        }
    }

    /// <summary>Writes <paramref name="data"/> to a file, creating its folder.</summary>
    public static void Save(TerrainData data, string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var full = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        using var file = File.Create(full);
        Write(data, file);
    }

    private static void WriteString(BinaryWriter w, string? s)
    {
        var bytes = Encoding.UTF8.GetBytes(s ?? "");
        if (bytes.Length > ushort.MaxValue) throw new ArgumentException("A layer path is too long.");
        w.Write((ushort)bytes.Length);
        w.Write(bytes);
    }

    private static string ReadString(BinaryReader r)
    {
        var length = r.ReadUInt16();
        var bytes = r.ReadBytes(length);
        if (bytes.Length != length) throw new EndOfStreamException();
        return Encoding.UTF8.GetString(bytes);
    }

    /// <summary>Parses <c>yeti:terrain/flat?samples=..&amp;size=..&amp;height=..&amp;chunk=..</c> into a flat terrain.</summary>
    internal static TerrainData Flat(string path)
    {
        const string prefix = AssetServer.VirtualScheme + "terrain/flat";
        if (!path.StartsWith(prefix, StringComparison.Ordinal)) throw new NotSupportedException($"'{path}' isn't a terrain path ({prefix}?samples=..&size=..).");
        int samples = 257, chunk = 32;
        float size = 256f, height = 100f;
        var q = path.IndexOf('?');
        if (q >= 0)
            foreach (var pair in path[(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = pair.IndexOf('=');
                if (eq < 0) continue;
                var value = pair[(eq + 1)..];
                switch (pair[..eq])
                {
                    case "samples": samples = int.Parse(value, CultureInfo.InvariantCulture); break;
                    case "chunk": chunk = int.Parse(value, CultureInfo.InvariantCulture); break;
                    case "size": size = float.Parse(value, CultureInfo.InvariantCulture); break;
                    case "height": height = float.Parse(value, CultureInfo.InvariantCulture); break;
                }
            }
        return new TerrainData(samples, samples, new Vector2(size), height, chunk);
    }
}

/// <summary>Loads <see cref="TerrainData"/> from <c>.terrain</c> files and <c>yeti:terrain/flat?...</c> paths, headlessly.</summary>
internal sealed class TerrainLoader(int maxSamples = TerrainFile.DefaultMaxLoadSamples) : IAssetLoader<TerrainData>
{
    public IReadOnlyList<string> Extensions { get; } = [];

    public TerrainData? LoadOnWorker(AssetLoadContext context)
    {
        if (context.IsVirtual) return TerrainFile.Flat(context.Path);
        if (!context.Path.EndsWith(".terrain", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException($"'{context.Path}' isn't a .terrain file.");
        using var stream = context.OpenRead();
        return TerrainFile.Read(stream, context.Path, maxSamples);
    }
}

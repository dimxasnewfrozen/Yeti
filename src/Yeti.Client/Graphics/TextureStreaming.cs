using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Yeti.Assets;
using Yeti.Backend;

namespace Yeti.Graphics;

/// <summary>
/// Texture streaming (M21 CT4; docs/design/shipping-essentials.md 3.6): keeps only the mips of KTX2 textures that the
/// camera needs, within a memory budget. A client resource, <b>off by default</b>: set <see cref="Enabled"/> before
/// textures load (for example in <c>app.OnStartup</c>).
/// </summary>
/// <remarks>
/// <para><b>What streams.</b> Textures loaded from KTX2 files (import products, see the "Textures and import" guide)
/// with more than one mip, while <see cref="Enabled"/> is true. They load with only their smallest mips that fit
/// <see cref="StartResidentBytes"/>, so loading is fast; then each one gains or loses mips as it is needed. PNG and
/// other sources, render targets and created textures never stream.</para>
/// <para><b>What decides.</b> The 3D renderer reports each visible mesh's texture with the projected diameter of the mesh's
/// bounding sphere; the mip wanted is <c>log2(textureSize × TexelDensity / diameter)</c>. A game's own renderer reports
/// with <see cref="Report"/>. A texture that has been reported but isn't any more (out of view) shrinks back to its
/// starting mips; a texture <b>no renderer ever reports</b> (2D sprites, UI, custom drawing) is promoted to full
/// detail, so streaming never blurs what it doesn't know about.</para>
/// <para><b>How.</b> Each frame, in <c>First</c>, the most needed changes are made within <see cref="EffectiveBudgetBytes"/> and
/// <see cref="MaxUploadBytesPerFrame"/>; over budget, the textures with the most detail to spare lose mips first. A
/// change re-creates the texture with more or fewer mips, read from the file on a worker (only the device's ordinary
/// create, upload and destroy calls, so it works the same on every backend), and swaps it in under the same handle, as
/// a hot reload does. Only the changed mips' byte ranges are read (a loose file, or a pack entry stored uncompressed, as
/// packs store KTX2), so reads stay within <see cref="MaxUploadBytesPerFrame"/> like the uploads.
/// <see cref="Hysteresis"/> and <see cref="CooldownSeconds"/> keep textures from thrashing.</para>
/// <para>Main thread only.</para>
/// </remarks>
public sealed class TextureStreaming
{
    private readonly AssetServer _assets;
    private readonly ILogger _log;
    private readonly StreamingPlanner _planner = new();
    private readonly Dictionary<int, int> _indexByAsset = [];
    private Tracked[] _tracked = new Tracked[16];
    private readonly List<(TextureAsset Asset, string Path)> _loaded = [];
    private readonly List<StreamingPlanner.Change> _changes = [];
    private readonly ConcurrentQueue<Result> _results = new();
    private readonly List<int> _gone = [];

    private struct Tracked
    {
        public int AssetId;
        public TextureAsset? Asset;
        public string File;
        public int Version; // bumped when the asset is replaced or untracked: older reads are stale
    }

    private sealed record Result(int Index, int Version, int Top, TextureLevels? Levels, Exception? Error);

    internal TextureStreaming(AssetServer assets, ILogger log)
    {
        _assets = assets;
        _log = log;
    }

    /// <summary>
    /// Whether KTX2 textures loaded from now on stream. Default false (off): every texture loads whole. Turning it off
    /// later leaves streamed textures as they are, with no further changes.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// The GPU memory streamed textures may hold together, in bytes; null (the default) follows the quality tier:
    /// <see cref="RenderQuality.TextureBudgetBytes"/>, which <see cref="QualityTier.TextureBudgetBytes"/> sets (by default
    /// 256 MiB Low, 512 MiB Medium, 1 GiB High, 2 GiB Ultra), or <see cref="DefaultBudgetBytes"/> when no tier caps it. A
    /// value set here wins over the tier. Textures never drop below their starting mips to meet it.
    /// </summary>
    public long? BudgetBytes { get; set; }

    /// <summary>The budget without a tier or a <see cref="BudgetBytes"/>: 512 MiB.</summary>
    public const long DefaultBudgetBytes = 512L << 20;

    /// <summary>The budget in force: <see cref="BudgetBytes"/>, else the quality tier's, else <see cref="DefaultBudgetBytes"/>.</summary>
    public long EffectiveBudgetBytes =>
        BudgetBytes ?? (Quality is { TextureBudgetBytes: > 0 and < long.MaxValue } q ? q.TextureBudgetBytes : DefaultBudgetBytes);

    /// <summary>The render quality the budget follows (set by <see cref="Client.ClientPlugin"/>).</summary>
    internal RenderQuality? Quality { get; set; }

    /// <summary>How much of each streamed texture loads at first: its smallest mips that fit in this many bytes. Default 64 KB.</summary>
    public int StartResidentBytes { get; set; } = 64 << 10;

    /// <summary>
    /// The mip data uploaded per frame by streaming changes, in bytes. Default 8 MB. The first change of a frame may
    /// exceed it, so a texture larger than the limit still streams in.
    /// </summary>
    public long MaxUploadBytesPerFrame { get; set; } = 8L << 20;

    /// <summary>
    /// Scales the detail wanted: 2 asks for twice the texels on screen (one mip sharper), 0.5 for half. Default 1 (one
    /// texel per pixel across the mesh's bounding sphere).
    /// </summary>
    public float TexelDensity { get; set; } = 1f;

    /// <summary>A texture loses mips only when it holds at least this many more than it wants, plus one. Default 1.</summary>
    public int Hysteresis { get; set; } = 1;

    /// <summary>A texture changes at most once in this many seconds (real time), except to get under the budget. Default 1.</summary>
    public double CooldownSeconds { get; set; } = 1.0;

    /// <summary>Textures that are streaming.</summary>
    public int StreamedCount => _planner.Count;

    /// <summary>The GPU memory streamed textures hold now, in bytes (a texture being re-created counts its larger size).</summary>
    public long ResidentBytes => _planner.ResidentBytes;

    /// <summary>Changes being read from their files.</summary>
    public int PendingCount => _planner.PendingCount;

    /// <summary>
    /// Reports that <paramref name="texture"/> is drawn this frame across about <paramref name="projectedSizePx"/>
    /// pixels (the larger side of what it covers on screen). For a game's own renderers; Yeti's 3D renderer reports the
    /// textures it draws itself. Call in <c>Render</c>; textures that don't stream are ignored.
    /// </summary>
    public void Report(Texture texture, float projectedSizePx) => ReportId(texture.Id, projectedSizePx);

    /// <summary>The resident top mip of a streamed texture (0 = full detail), or -1 if it doesn't stream. For tests and the editor.</summary>
    public int ResidentMip(Texture texture) => _indexByAsset.TryGetValue(texture.Id, out var i) ? _planner.Top(i) : -1;

    internal void ReportId(int assetId, float projectedSizePx)
    {
        if (assetId <= 0 || !_indexByAsset.TryGetValue(assetId, out var index)) return;
        var header = _tracked[index].Asset!.Ktx!;
        var size = Math.Max(header.Width, header.Height) * Math.Max(1e-3f, TexelDensity);
        _planner.Report(index, projectedSizePx <= 0 ? float.PositiveInfinity : MathF.Log2(size / projectedSizePx));
    }

    /// <summary>The top mip a KTX2 texture loads with when streaming: the most detailed one whose mips fit <see cref="StartResidentBytes"/> (the smallest mip at least).</summary>
    internal int StartTop(Ktx2Header header, Func<TextureFormat, bool> supports)
    {
        var levels = header.Levels.Count;
        if (!Enabled || levels <= 1) return 0;
        var decoded = header.Format.IsBlockCompressed() && !supports(header.Format);
        long total = 0;
        var top = levels - 1;
        for (var i = levels - 1; i >= 0; i--)
        {
            total += UploadedBytes(header, i, decoded);
            if (total > StartResidentBytes) break;
            top = i;
        }
        return top;
    }

    private static long UploadedBytes(Ktx2Header header, int level, bool decoded) =>
        decoded ? (long)header.Levels[level].Width * header.Levels[level].Height * 4 : header.Levels[level].Length;

    /// <summary>The texture loader finished a streamed texture (<see cref="TextureAsset.TopLevel"/> &gt; 0 or more mips than it holds).</summary>
    internal void Loaded(TextureAsset asset, string path) => _loaded.Add((asset, path));

    /// <summary>Plans and carries out this frame's changes (the <c>First</c> system). <paramref name="now"/> is real time in seconds.</summary>
    internal void Update(double now)
    {
        TrackLoaded(now);
        Prune();
        while (_results.TryDequeue(out var result)) Apply(result, now);
        if (_planner.Count == 0) return;
        _planner.Plan(now, EffectiveBudgetBytes, MaxUploadBytesPerFrame, Hysteresis, CooldownSeconds, _changes);
        foreach (var change in _changes) Read(change);
    }

    private void TrackLoaded(double now)
    {
        if (_loaded.Count == 0) return;
        Span<long> scratch = stackalloc long[16]; // a KTX2 file has at most 15 levels
        foreach (var (asset, path) in _loaded)
        {
            if (asset.Ktx is not { } header || asset.Handle.IsNull) continue;
            // The asset's key is the source's when the file read was its import product.
            if (!TryFind(TextureLoader.SourceOfProduct(path), asset, out var id) && !TryFind(path, asset, out id)) continue;
            if (_indexByAsset.Remove(id, out var old)) Untrack(old); // a hot reload replaced it
            var decoded = header.Format.IsBlockCompressed() && GpuInterop.HasDevice && GpuInterop.Device.Describe(asset.Handle).Format == TextureFormat.Rgba8;
            var bytes = scratch[..header.Levels.Count];
            for (var i = 0; i < bytes.Length; i++) bytes[i] = UploadedBytes(header, i, decoded);
            var index = _planner.Add(bytes, asset.TopLevel, now);
            if (index >= _tracked.Length) Array.Resize(ref _tracked, Math.Max(index + 1, _tracked.Length * 2));
            _tracked[index] = new Tracked { AssetId = id, Asset = asset, File = path, Version = _tracked[index].Version + 1 };
            _indexByAsset[id] = index;
        }
        _loaded.Clear();
    }

    private bool TryFind(string path, TextureAsset asset, out int id) =>
        _assets.TryGetId<TextureAsset>(path, out id) && _assets.TryGet<TextureAsset>(id, out var current) && ReferenceEquals(current, asset);

    /// <summary>Stops tracking textures that were unloaded or replaced.</summary>
    private void Prune()
    {
        foreach (var (id, index) in _indexByAsset)
            if (!_assets.TryGet<TextureAsset>(id, out var current) || !ReferenceEquals(current, _tracked[index].Asset)) _gone.Add(id);
        foreach (var id in _gone)
            if (_indexByAsset.Remove(id, out var index)) Untrack(index);
        _gone.Clear();
    }

    private void Untrack(int index)
    {
        _planner.Remove(index);
        _tracked[index] = new Tracked { Version = _tracked[index].Version + 1, File = "" };
    }

    /// <summary>Reads the change's mips from the file on a worker and prepares them as the device takes them.</summary>
    private void Read(StreamingPlanner.Change change)
    {
        var t = _tracked[change.Index];
        var header = t.Asset!.Ktx!;
        var files = _assets.Files;
        var (index, version, top, file) = (change.Index, t.Version, change.Top, t.File);
        if (ReadInline) Work();
        else ThreadPool.UnsafeQueueUserWorkItem(_ => Work(), null);

        void Work()
        {
            try
            {
                var (current, levels) = ReadLevels(files, file, top);
                if (current.Levels.Count != header.Levels.Count || current.Format != header.Format)
                    throw new InvalidDataException($"{file} changed on disk while streaming.");
                _results.Enqueue(new Result(index, version, top, TextureLoader.PrepareLevels(current, levels, top, GpuInterop.SupportsFormat), null));
            }
            catch (Exception e)
            {
                _results.Enqueue(new Result(index, version, top, null, e));
            }
        }
    }

    /// <summary>
    /// Reads mips <paramref name="top"/>..last of a KTX2 file: with a seekable stream (a loose file, or a pack entry
    /// stored uncompressed) only the header, the level index and those levels' byte ranges; otherwise the whole file.
    /// Each level's file bytes are at most what it uploads, so reads stay within <see cref="MaxUploadBytesPerFrame"/>
    /// like the uploads (plus the small header). Counts what it reads in <see cref="BytesRead"/>.
    /// </summary>
    internal (Ktx2Header Header, byte[][] Levels) ReadLevels(IFileProvider files, string file, int top)
    {
        using var stream = files.OpenRead(file);
        Ktx2Header header;
        byte[][] levels;
        if (stream.CanSeek)
        {
            var length = stream.Length;
            var start = new byte[Ktx2Header.FixedBytes];
            stream.ReadExactly(start);
            var head = new byte[Ktx2Header.HeaderBytes(start)];
            start.CopyTo(head, 0);
            stream.ReadExactly(head.AsSpan(start.Length));
            header = Ktx2Header.Parse(head, length);
            if (top >= header.Levels.Count) throw new InvalidDataException($"{file} has no mip {top}.");
            levels = new byte[header.Levels.Count - top][];
            long read = head.Length;
            for (var i = 0; i < levels.Length; i++)
            {
                levels[i] = header.ReadLevel(stream, top + i);
                read += levels[i].Length;
            }
            Interlocked.Add(ref _bytesRead, read);
            return (header, levels);
        }
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        var bytes = copy.GetBuffer().AsSpan(0, (int)copy.Length);
        header = Ktx2Header.Parse(bytes, bytes.Length);
        if (top >= header.Levels.Count) throw new InvalidDataException($"{file} has no mip {top}.");
        levels = new byte[header.Levels.Count - top][];
        for (var i = 0; i < levels.Length; i++) levels[i] = header.LevelData(bytes, top + i).ToArray();
        Interlocked.Add(ref _bytesRead, bytes.Length);
        return (header, levels);
    }

    private long _bytesRead;

    /// <summary>Bytes streaming has read from texture files so far (headers and mip levels; whole files where a stream can't seek). For tests and stats.</summary>
    internal long BytesRead => Interlocked.Read(ref _bytesRead);

    /// <summary>Reads files on the calling thread instead of a worker, so a test sees each change at the next <see cref="Update"/>.</summary>
    internal bool ReadInline { get; set; }

    /// <summary>Swaps a finished read in: a new texture with the new mips, under the asset's handle; the old one is destroyed.</summary>
    private void Apply(Result result, double now)
    {
        if (result.Index >= _tracked.Length || _tracked[result.Index].Version != result.Version || _tracked[result.Index].Asset is not { } asset)
            return; // untracked or replaced meanwhile
        if (result.Levels is not { } levels || !GpuInterop.HasDevice)
        {
            _planner.Cancel(result.Index);
            if (result.Error != null) _log.LogWarning("Streaming {File} failed: {Reason}", _tracked[result.Index].File, result.Error.Message);
            return;
        }
        var device = GpuInterop.Device;
        var old = asset.Handle;
        var sampler = device.TextureSampler(old);
        var count = levels.Data.Length;
        sampler = sampler with { MipFilter = count == 1 ? MipFilter.None : sampler.MipFilter == MipFilter.None ? MipFilter.Nearest : sampler.MipFilter };
        asset.Handle = TextureLoader.CreateFromLevels(levels, sampler, device.Describe(old).Name);
        asset.Gpu = new TextureView(asset.Handle, asset.Gpu.Width, asset.Gpu.Height); // the file's size: UVs don't change
        asset.TopLevel = result.Top;
        GpuInterop.Destroy(old);
        _planner.Complete(result.Index, result.Top, now);
    }
}

/// <summary>Runs <see cref="TextureStreaming"/> each frame in <c>First</c>, after the asset server has finished loads.</summary>
internal sealed class TextureStreamingSystem(TextureStreaming streaming) : GameSystem
{
    private Time? _time;

    protected override void OnAttach() => _time = App.Resources.Get<Time>();

    protected override void OnUpdate() => streaming.Update(_time!.RealElapsed);
}

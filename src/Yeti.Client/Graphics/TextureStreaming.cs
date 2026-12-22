using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Extensions.Logging;
using Yeti.Assets;
using Yeti.Backend;

namespace Yeti.Graphics;

/// <summary>What <see cref="TextureStreaming"/> holds and is doing (<see cref="TextureStreaming.Stats"/>), for a debug panel.</summary>
/// <param name="Textures">Textures that can stream.</param>
/// <param name="ResidentBytes">The GPU memory they hold now (a texture being changed counts its larger size).</param>
/// <param name="WantedBytes">What the mips wanted last frame would take, whatever the budget.</param>
/// <param name="FullBytes">What they would take with every mip, as without streaming.</param>
/// <param name="BudgetBytes">The budget in force.</param>
/// <param name="Bias">Mips taken off every texture in view to fit the budget (0 when everything wanted fits).</param>
/// <param name="Pending">Changes being read, decoded, uploaded or faded out.</param>
/// <param name="UploadBytes">Bytes waiting to be uploaded.</param>
/// <param name="BytesUploaded">Bytes uploaded since the start.</param>
public readonly record struct TextureStreamingStats(int Textures, long ResidentBytes, long WantedBytes, long FullBytes, long BudgetBytes,
    float Bias, int Pending, long UploadBytes, long BytesUploaded);

/// <summary>
/// Texture streaming: keeps only the mips the cameras need on the GPU, within a memory budget. A client resource,
/// <b>off by default</b>: turn it on with <see cref="Enabled"/> or a quality tier (<see cref="QualityTier.TextureStreaming"/>)
/// before textures load.
/// </summary>
/// <remarks>
/// <para><b>What streams.</b> On native Vulkan, every mipmapped texture that comes from a file: KTX2 files, other image
/// files with <see cref="TextureFilter.Trilinear"/> filtering, terrain layers, and glTF models' material maps. On SDL3 and
/// OpenGL only KTX2 textures. Never fonts, render targets, created textures, or anything without mips.</para>
/// <para>They load with only their smallest mips that fit <see cref="StartResidentBytes"/>, then gain and lose mips as
/// they are needed. A KTX2 file's mips are read one by one; a PNG has to be read and decoded whole each time it gains
/// mips, so streaming it saves GPU memory, not disk reads.</para>
/// <para><b>What decides.</b> The 3D renderers report the textures of each mesh they draw with its size on screen and the
/// detail its UVs give it. A game's own renderer reports with <see cref="Report(Texture, float)"/>. A texture that has been
/// reported but isn't any more (out of view) keeps its mips for <see cref="EvictAfterSeconds"/>, or until others need the
/// memory. One <b>no renderer ever claims</b> (2D sprites, UI, a sky, custom drawing) is loaded in full where the
/// budget has room after what the renderers want: it never makes what is in view blurrier. Report it, or keep it out with
/// <see cref="Filter"/>, when it must stay sharp in a tight budget.</para>
/// <para><b>How.</b> Each frame, in <c>First</c>, the most needed changes are made within <see cref="EffectiveBudgetBytes"/> and
/// <see cref="MaxUploadBytesPerFrame"/>. When the budget can't hold everything wanted, every texture in view gives up the
/// same number of mips (<see cref="TextureStreamingStats.Bias"/>). Files are read and decoded on workers; the new texture
/// is swapped in under the same handle, as a hot reload does, and its new mips fade in over <see cref="FadeSeconds"/>.
/// <see cref="Hysteresis"/> and <see cref="CooldownSeconds"/> keep textures from thrashing.</para>
/// <para>Main thread only.</para>
/// </remarks>
public sealed partial class TextureStreaming
{
    private readonly AssetServer _assets;
    private readonly ILogger _log;
    private readonly StreamingPlanner _planner = new();
    private readonly Dictionary<int, int> _indexByAsset = [];
    private Tracked[] _tracked = new Tracked[16];
    private readonly List<(TextureAsset Asset, string Path, MipFilter Mips)> _loaded = [];
    private readonly List<StreamingPlanner.Change> _changes = [];
    private readonly ConcurrentQueue<Result> _results = new();
    private readonly List<int> _gone = [];
    private readonly List<int> _uploads = []; // tracked textures with levels to upload, in order
    private readonly List<int> _fades = []; // tracked textures whose sampler's MinLod is moving
    private double _now, _claimsFrom = double.NegativeInfinity;
    private ulong _gathered;
    private bool _wasEnabled;
    private long _bytesRead, _bytesUploaded, _uploadBytes;
    private int _reading;

    /// <summary>One streamed texture.</summary>
    private struct Tracked
    {
        public TextureAsset? Asset; // a texture asset, or
        public ModelAsset? Model; // a model's material map
        public int Material, Map;
        public Ktx2Header? Ktx; // the file's levels, or
        public ImageSource? Image; // an image without any
        public string File;
        public int Width, Height, Levels; // mip 0's size and the whole chain
        public int Version; // bumped when the texture is replaced or untracked: older reads are stale
        public bool Failed; // a failed read was logged
        public MipFilter Mips; // the filter between mips it is meant to have: a sampler has none while one level is resident
        public GpuTexture Next; // the texture of a change in flight, not drawn yet
        public byte[][]? Upload; // its levels that have to be uploaded, from NextTop on
        public int NextTop, UploadLevel, UploadRow;
        public float MinLod, MinLodSet, FadeTo, FadeRate; // the fade now, as the sampler has it, its end, and mips per second
        public int DropTo; // the top to demote to when a fade out ends, or -1
    }

    /// <summary>What a worker read: the mip levels, or why it couldn't.</summary>
    private sealed record Result(int Index, int Version, int Top, TextureLevels? Levels, Exception? Error);

    internal TextureStreaming(AssetServer assets, ILogger log)
    {
        _assets = assets;
        _log = log;
    }

    // ---------------------------------------------------------------- settings

    private bool? _enabled;

    /// <summary>
    /// Whether textures stream. Until it is set, it follows the quality tier (<see cref="RenderQuality.TextureStreaming"/>,
    /// default false: every texture loads whole). The player's <see cref="GraphicsSettings.TextureStreaming"/> wins over
    /// both. On native Vulkan it applies live: turned on, loaded textures shrink to what is needed as memory is; turned
    /// off, they load in full again. Elsewhere it is read as textures load.
    /// </summary>
    public bool Enabled
    {
        get => _switch ?? Quality?.PlayerTextureStreaming ?? _enabled ?? Quality?.TextureStreaming ?? false;
        set => _enabled = value;
    }

    /// <summary>
    /// The GPU memory streamed textures may hold together, in bytes; null (the default) follows the quality tier:
    /// <see cref="RenderQuality.TextureBudgetBytes"/>, which <see cref="QualityTier.TextureBudgetBytes"/> sets (by default
    /// 256 MiB Low, 512 MiB Medium, 1 GiB High, 2 GiB Ultra), or <see cref="DefaultBudgetBytes"/> when no tier caps it. A
    /// value set here wins over the tier, and the player's <see cref="GraphicsSettings.TextureBudgetMegabytes"/> over both.
    /// Textures never drop below their starting mips to meet it, and a change in progress briefly holds both its textures.
    /// </summary>
    public long? BudgetBytes { get; set; }

    /// <summary>The budget without a tier or a <see cref="BudgetBytes"/>: 512 MiB.</summary>
    public const long DefaultBudgetBytes = 512L << 20;

    /// <summary>The budget in force: the player's, else <see cref="BudgetBytes"/>, else the quality tier's, else <see cref="DefaultBudgetBytes"/>.</summary>
    public long EffectiveBudgetBytes => _switchBudget ?? Quality?.PlayerTextureBudgetBytes ?? BudgetBytes
        ?? (Quality is { TextureBudgetBytes: > 0 and < long.MaxValue } q ? q.TextureBudgetBytes : DefaultBudgetBytes);

    /// <summary>The render quality the settings follow (set by <see cref="Client.ClientPlugin"/>).</summary>
    internal RenderQuality? Quality { get; set; }

    /// <summary>How much of each streamed texture loads at first and always stays: its smallest mips that fit in this many bytes. Default 64 KB.</summary>
    public int StartResidentBytes { get; set; } = 64 << 10;

    /// <summary>
    /// The mip data uploaded per frame by streaming changes, in bytes. Default 8 MB. On native Vulkan larger changes are
    /// split over frames; elsewhere the first change of a frame may exceed it, so a large texture still streams in.
    /// </summary>
    public long MaxUploadBytesPerFrame { get; set; } = 8L << 20;

    /// <summary>
    /// The most textures gaining mips at once (being read, decoded or uploaded). Default 4. It also bounds the system memory
    /// decoded images take on the way to the GPU.
    /// </summary>
    public int MaxConcurrentReads { get; set; } = 4;

    /// <summary>
    /// Scales the detail wanted: 2 asks for twice the texels on screen (one mip sharper), 0.5 for half. Default 1 (one
    /// texel per pixel).
    /// </summary>
    public float TexelDensity { get; set; } = 1f;

    /// <summary>A texture loses mips only when it holds at least this many more than it needs, plus one (memory pressure ignores it). Default 1.</summary>
    public int Hysteresis { get; set; } = 1;

    /// <summary>A texture changes at most once in this many seconds (real time), except to get under the budget. Default 1.</summary>
    public double CooldownSeconds { get; set; } = 1.0;

    /// <summary>How long mips nothing needs stay loaded while the budget has room for them. Default 10 seconds.</summary>
    public double EvictAfterSeconds { get; set; } = 10.0;

    /// <summary>How long new mips take to fade in, and visible ones to fade out. Default 0.25 seconds; 0 swaps at once. Native Vulkan only.</summary>
    public double FadeSeconds { get; set; } = 0.25;

    /// <summary>
    /// Finishes every change in the frame that asks for it: reads and uploads aren't spread over frames, nothing fades, and
    /// delays count frames (at 60 per second) instead of real time. Frames then stall, but frame N shows the same textures on
    /// every run: for screenshots and tests. Default false.
    /// </summary>
    public bool Synchronous { get; set; }

    /// <summary>
    /// Asked for the path of each texture and model file that could stream, on any thread; false loads it whole, always. Use
    /// it for mipmapped images that hold data rather than a picture, or that must never start blurry. Null (the default)
    /// streams all of them.
    /// </summary>
    public Func<string, bool>? Filter { get; set; }

    // ---------------------------------------------------------------- state

    /// <summary>Textures that can stream.</summary>
    public int StreamedCount => _planner.Count;

    /// <summary>The GPU memory streamed textures hold now, in bytes (a texture being changed counts its larger size).</summary>
    public long ResidentBytes => _planner.ResidentBytes;

    /// <summary>Changes being read, decoded, uploaded or faded out.</summary>
    public int PendingCount => _planner.PendingCount;

    /// <summary>Memory, budget and work in progress.</summary>
    public TextureStreamingStats Stats => new(_planner.Count, _planner.ResidentBytes, _planner.WantedBytes, _planner.FullBytes, EffectiveBudgetBytes,
        _planner.Bias, _planner.PendingCount, _uploadBytes, _bytesUploaded);

    /// <summary>Whether nothing is in progress: no reads, uploads or fades, and the last frame started none.</summary>
    public bool Settled => _planner.PendingCount == 0 && _fades.Count == 0 && _changes.Count == 0 && _loaded.Count == 0;

    /// <summary>The resident top mip of a streamed texture (0 = full detail), or -1 if it doesn't stream. For tests and the editor.</summary>
    public int ResidentMip(Texture texture) => _indexByAsset.TryGetValue(texture.Id, out var i) ? _planner.Top(i) : -1;

    /// <summary>Whether the device can stream more than KTX2 files: contract v2's full tier (native Vulkan).</summary>
    internal static bool Native => GpuInterop.HasDevice && Copier != null;

    private static IGpuDevice2? Copier => CopierForTests ?? (GpuInterop.Device is IGpuDevice2 { Caps2.IsFull: true } full ? full : null);

    /// <summary>Tests: the full-tier device beside a recording v1 device.</summary>
    internal static IGpuDevice2? CopierForTests { get; set; }

    /// <summary>Whether renderers should report: something can stream and streaming is on.</summary>
    internal bool Reporting => _planner.Count > 0 && Enabled;

    private bool Allows(string path) => Filter?.Invoke(path) ?? true;

    // ---------------------------------------------------------------- loading

    /// <summary>The top mip a KTX2 texture loads with when streaming: the most detailed one whose mips fit <see cref="StartResidentBytes"/> (the smallest mip at least).</summary>
    internal int StartTop(Ktx2Header header, Func<TextureFormat, bool> supports, string path)
    {
        if (!Enabled || header.Levels.Count <= 1 || !Allows(path)) return 0;
        return FloorOf(header, header.Format.IsBlockCompressed() && !supports(header.Format));
    }

    private int FloorOf(Ktx2Header header, bool decoded)
    {
        long total = 0;
        var top = header.Levels.Count - 1;
        for (var i = top; i >= 0; i--)
        {
            total += UploadedBytes(header, i, decoded);
            if (total > StartResidentBytes) break;
            top = i;
        }
        return top;
    }

    /// <summary>
    /// The top mip an image of <paramref name="width"/>×<paramref name="height"/> without mips of its own loads with (native
    /// Vulkan); 0 when it loads whole.
    /// </summary>
    internal int StartTop(int width, int height, string path) =>
        Enabled && Native && Allows(path) ? MipChain.StartLevel(width, height, StartResidentBytes) : 0;

    /// <summary>The bytes a model's streamed maps start with, for the importer; 0 to load them whole.</summary>
    internal int ModelStartBytes(string path) => Enabled && Native && Allows(path) ? Math.Max(1, StartResidentBytes) : 0;

    private static long UploadedBytes(Ktx2Header header, int level, bool decoded) =>
        decoded ? (long)header.Levels[level].Width * header.Levels[level].Height * 4 : header.Levels[level].Length;

    /// <summary>The texture loader finished a mipmapped texture from a file: it is tracked if it can stream, and sampled with <paramref name="filter"/>.</summary>
    internal void Loaded(TextureAsset asset, string path, TextureFilter filter)
    {
        if ((Native || (asset.Ktx != null && Enabled)) && Allows(path)) _loaded.Add((asset, path, filter == TextureFilter.Trilinear ? MipFilter.Linear : MipFilter.Nearest));
    }

    /// <summary>The model loader finished a model: its material maps with a source are tracked (native Vulkan).</summary>
    internal void Loaded(ModelAsset model, string path)
    {
        var maps = model.Native.Streamed;
        if (maps.Count == 0 || !Native || !Allows(path)) return;
        Span<long> scratch = stackalloc long[MaxLevels];
        var tracked = new int[model.Native.MaterialCount][];
        foreach (var map in maps)
        {
            var index = Track(LevelBytes(map.Width, map.Height, scratch), map.Top, Math.Max(map.Top, MipChain.StartLevel(map.Width, map.Height, StartResidentBytes)), new Tracked
            {
                Model = model, Material = map.Material, Map = map.Map, Image = map.Source, File = map.Source.Path, Width = map.Width, Height = map.Height,
                Mips = MipFilter.Linear,
            });
            tracked[map.Material] = tracked[map.Material] is { } known ? [.. known, index] : [index];
        }
        model.StreamedMaps = tracked;
        model.UvDensity = new float[model.Native.MeshCount];
        for (var i = 0; i < model.UvDensity.Length; i++)
            if (tracked[ModelRendererKind.MaterialIndex(model.Native, i)] != null)
                model.UvDensity[i] = UvDensity.Of(model.Native.Meshes[i]) / MathF.Max(1e-6f, RenderQueue3D.MaxScale(model.Transform));
    }

    /// <summary>A model is being unloaded or replaced: its maps aren't tracked any more (the model loader destroys them).</summary>
    internal void Unloaded(ModelAsset model)
    {
        if (model.StreamedMaps is not { } tracked) return;
        model.StreamedMaps = null;
        foreach (var maps in tracked)
            if (maps != null)
                foreach (var index in maps) Untrack(index);
    }

    private const int MaxLevels = 32;

    private static Span<long> LevelBytes(int width, int height, Span<long> scratch)
    {
        var bytes = scratch[..MipChain.Levels(width, height)];
        for (var i = 0; i < bytes.Length; i++)
        {
            var (w, h) = TextureFormats.LevelSize(width, height, i);
            bytes[i] = (long)w * h * 4;
        }
        return bytes;
    }

    private int Track(ReadOnlySpan<long> bytes, int top, int floor, in Tracked t)
    {
        var index = _planner.Add(bytes, top, _now, floor);
        _claimsFrom = _now;
        if (index >= _tracked.Length) Array.Resize(ref _tracked, Math.Max(index + 1, _tracked.Length * 2));
        _tracked[index] = t with { Levels = bytes.Length, Version = _tracked[index].Version + 1, DropTo = -1 };
        return index;
    }

    private void TrackLoaded()
    {
        if (_loaded.Count == 0) return;
        Span<long> scratch = stackalloc long[MaxLevels];
        foreach (var (asset, path, mips) in _loaded)
        {
            if (asset.Handle.IsNull) continue;
            // The asset's key is the source's when the file read was its import product.
            if (!TryFind(TextureLoader.SourceOfProduct(path), asset, out var id) && !TryFind(path, asset, out id)) continue;
            if (_indexByAsset.Remove(id, out var old)) Untrack(old); // a hot reload replaced it
            var t = new Tracked { Asset = asset, File = path, Ktx = asset.Ktx, Width = asset.Gpu.Width, Height = asset.Gpu.Height, Mips = mips };
            scoped Span<long> bytes;
            int floor;
            if (asset.Ktx is { } header)
            {
                var decoded = header.Format.IsBlockCompressed() && GpuInterop.HasDevice && GpuInterop.Device.Describe(asset.Handle).Format == TextureFormat.Rgba8;
                bytes = scratch[..header.Levels.Count];
                for (var i = 0; i < bytes.Length; i++) bytes[i] = UploadedBytes(header, i, decoded);
                floor = FloorOf(header, decoded);
            }
            else
            {
                t.Image = new ImageSource(path, 0, -1, Path.GetExtension(path));
                bytes = LevelBytes(t.Width, t.Height, scratch);
                floor = MipChain.StartLevel(t.Width, t.Height, StartResidentBytes);
            }
            _indexByAsset[id] = Track(bytes, asset.TopLevel, Math.Max(floor, asset.TopLevel), t);
        }
        _loaded.Clear();
    }

    private bool TryFind(string path, TextureAsset asset, out int id) =>
        _assets.TryGetId<TextureAsset>(path, out id) && _assets.TryGet<TextureAsset>(id, out var current) && ReferenceEquals(current, asset);

    /// <summary>Stops tracking texture assets that were unloaded or replaced (the model loader says so for models).</summary>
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
        ref var t = ref _tracked[index];
        if (t.Upload != null)
        {
            // An upload in progress: its texture was never drawn.
            _uploads.Remove(index);
            _uploadBytes -= Remaining(t);
            GpuInterop.Destroy(t.Next);
        }
        _fades.Remove(index);
        _planner.Remove(index);
        t = new Tracked { Version = t.Version + 1, File = "", DropTo = -1 };
    }

    // ---------------------------------------------------------------- the frame

    /// <summary>How long a loaded texture may stay unclaimed by the 3D renderers before it is loaded in full.</summary>
    internal double GraceSeconds { get; set; } = 0.5;

    /// <summary>How long a want lasts without being reported again, so a view drawn once (a reflection probe, an impostor) gets its mips.</summary>
    internal double LingerSeconds { get; set; } = 1;

    /// <summary>How long a texture whose read failed is left alone (a file being saved, a disk error).</summary>
    private const double RetrySeconds = 5;

    /// <summary>The most textures a <see cref="Synchronous"/> frame changes: enough to settle in a few frames, few enough to hold their pixels.</summary>
    private const int SynchronousReads = 16;

    /// <summary>Plans and carries out this frame's changes (the <c>First</c> system). <paramref name="now"/> is real time in seconds.</summary>
    internal void Update(double now)
    {
        var elapsed = Synchronous ? 1 / 60.0 : Math.Max(0, now - _now);
        _now = Synchronous ? _now + elapsed : now;
        TrackLoaded();
        Prune();
        TakeResults();
        Upload(Synchronous ? long.MaxValue : Math.Max(1, MaxUploadBytesPerFrame));
        Fade((float)elapsed);
        _changes.Clear();
        var whole = !Enabled;
        if (!whole && !_wasEnabled)
        {
            // Turned on: nothing was reported until now, so renderers get their time to claim what is loaded.
            _claimsFrom = _now;
            _planner.RestartGrace(_now);
        }
        _wasEnabled = !whole;
        if (_planner.Count == 0) return;
        var native = Native;
        _planner.Plan(_now, new StreamingPlanner.Limits(whole ? long.MaxValue : EffectiveBudgetBytes, Synchronous || native ? long.MaxValue : MaxUploadBytesPerFrame,
            Hysteresis, Synchronous ? 0 : CooldownSeconds, EvictAfterSeconds, GraceSeconds, Synchronous ? SynchronousReads : Math.Max(1, MaxConcurrentReads),
            whole, FreeDemotions: native, LingerSeconds: LingerSeconds), _changes);
        foreach (var change in _changes) Begin(change, native);
        if (!Synchronous) return;
        while (Volatile.Read(ref _reading) > 0) Thread.Sleep(0); // the workers finish this frame's reads
        TakeResults();
        Upload(long.MaxValue);
    }

    private void Begin(in StreamingPlanner.Change change, bool native)
    {
        ref var t = ref _tracked[change.Index];
        var top = _planner.Top(change.Index);
        if (!native || change.Top < top)
        {
            // Native: only the mips it lacks; the rest is copied from the texture it has.
            Read(change.Index, change.Top, native ? top - change.Top : t.Levels - change.Top);
            return;
        }
        t.DropTo = change.Top;
        if (FadeSeconds > 0 && !Synchronous && _planner.Seen(change.Index)) StartFade(change.Index, t.MinLod, change.Top - top);
        else Drop(change.Index);
    }

    /// <summary>Demotes a texture (native): a smaller one with copies of the mips that stay.</summary>
    private void Drop(int index)
    {
        ref var t = ref _tracked[index];
        t.NextTop = t.DropTo;
        t.DropTo = -1;
        t.Next = Create(t);
        Swap(index);
    }

    /// <summary>The device texture for file mips <see cref="Tracked.NextTop"/>..last, like the one it replaces; its contents aren't there yet.</summary>
    private static GpuTexture Create(in Tracked t)
    {
        var (w, h) = TextureFormats.LevelSize(t.Width, t.Height, t.NextTop);
        var desc = GpuInterop.Device.Describe(Handle(t));
        return GpuInterop.Device.CreateTexture(new TextureDesc(w, h, desc.Format, TextureUsage.Sampled, t.Levels - t.NextTop, Name: desc.Name));
    }

    private static GpuTexture Handle(in Tracked t) => t.Asset != null ? t.Asset.Handle : t.Model!.Native.Materials[t.Material].Maps[t.Map].Texture;

    /// <summary>Reads <paramref name="count"/> mips from <paramref name="top"/> on a worker and prepares them as the device takes them.</summary>
    private void Read(int index, int top, int count)
    {
        var t = _tracked[index];
        var files = _assets.Files;
        Interlocked.Increment(ref _reading);
        if (ReadInline) Work();
        else ThreadPool.UnsafeQueueUserWorkItem(_ => Work(), null);

        void Work()
        {
            Result result;
            try
            {
                result = new Result(index, t.Version, top, t.Ktx != null ? ReadKtx2(files, t, top, count) : ReadImage(files, t, top, count), null);
            }
            catch (Exception e)
            {
                result = new Result(index, t.Version, top, null, e);
            }
            _results.Enqueue(result);
            Interlocked.Decrement(ref _reading);
        }
    }

    private TextureLevels ReadKtx2(IFileProvider files, in Tracked t, int top, int count)
    {
        var (current, levels) = ReadLevels(files, t.File, top, count);
        if (current.Levels.Count != t.Ktx!.Levels.Count || current.Format != t.Ktx.Format || current.Width != t.Width || current.Height != t.Height)
            throw new InvalidDataException($"{t.File} changed on disk while streaming.");
        return TextureLoader.PrepareLevels(current, levels, top, GpuInterop.SupportsFormat);
    }

    /// <summary>Decodes an image file (whole: it has no mips) and makes the mips asked for.</summary>
    private TextureLevels ReadImage(IFileProvider files, in Tracked t, int top, int count)
    {
        var source = t.Image!;
        byte[] bytes;
        if (source.Length < 0) bytes = files.ReadAllBytes(source.Path);
        else
        {
            using var stream = files.OpenRead(source.Path);
            Skip(stream, source.Offset);
            bytes = new byte[source.Length];
            stream.ReadExactly(bytes);
        }
        Interlocked.Add(ref _bytesRead, bytes.Length);
        if (!GpuInterop.Importers.TryDecodeImage(bytes, source.Extension.ToLowerInvariant(), out var image, out var error) || image == null)
            throw new InvalidDataException($"Could not decode the image '{source.Path}': {error}");
        if (image.Width != t.Width || image.Height != t.Height || image.Format != TextureFormat.Rgba8)
            throw new InvalidDataException($"{source.Path} changed on disk while streaming.");
        var (w, h) = TextureFormats.LevelSize(t.Width, t.Height, top);
        return new TextureLevels(TextureFormat.Rgba8, w, h, MipChain.Build(MipChain.Extract(image, source.Channel), top, count), false);
    }

    private static void Skip(Stream stream, long bytes)
    {
        if (stream.CanSeek)
        {
            stream.Seek(bytes, SeekOrigin.Begin);
            return;
        }
        Span<byte> scratch = stackalloc byte[4096];
        while (bytes > 0)
        {
            var part = scratch[..(int)Math.Min(bytes, scratch.Length)];
            stream.ReadExactly(part);
            bytes -= part.Length;
        }
    }

    /// <summary>
    /// Reads <paramref name="count"/> mips (all the rest when negative) from <paramref name="top"/> of a KTX2 file: with a
    /// seekable stream (a loose file, or a pack entry stored uncompressed) only the header, the level index and those
    /// levels' byte ranges; otherwise the whole file. Counts what it reads in <see cref="BytesRead"/>.
    /// </summary>
    internal (Ktx2Header Header, byte[][] Levels) ReadLevels(IFileProvider files, string file, int top, int count = -1)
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
            levels = new byte[Count(header)][];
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
        levels = new byte[Count(header)][];
        for (var i = 0; i < levels.Length; i++) levels[i] = header.LevelData(bytes, top + i).ToArray();
        Interlocked.Add(ref _bytesRead, bytes.Length);
        return (header, levels);

        int Count(Ktx2Header h)
        {
            var wanted = count < 0 ? h.Levels.Count - top : count;
            return wanted > 0 && top + wanted <= h.Levels.Count ? wanted : throw new InvalidDataException($"{file} has no mip {top + Math.Max(1, wanted) - 1}.");
        }
    }

    /// <summary>Bytes streaming has read from texture files so far (KTX2 headers and mip levels, whole files where a stream can't seek, and encoded images). For tests and stats.</summary>
    internal long BytesRead => Interlocked.Read(ref _bytesRead);

    /// <summary>Reads files on the calling thread instead of a worker, so a test sees each change at the next <see cref="Update"/>.</summary>
    internal bool ReadInline { get; set; }

    /// <summary>Takes finished reads: each gets its new device texture and joins the upload queue.</summary>
    private void TakeResults()
    {
        while (_results.TryDequeue(out var result))
        {
            if (result.Index >= _tracked.Length || _tracked[result.Index].Version != result.Version) continue; // untracked or replaced meanwhile
            ref var t = ref _tracked[result.Index];
            if (result.Levels is not { } levels || !GpuInterop.HasDevice)
            {
                _planner.Cancel(result.Index, _now + RetrySeconds);
                if (result.Error != null && !t.Failed) _log.LogWarning("Streaming {File} failed: {Reason}", t.File, result.Error.Message);
                t.Failed = true;
                continue;
            }
            t.NextTop = result.Top;
            t.Next = Create(t);
            t.Upload = levels.Data;
            t.UploadLevel = t.UploadRow = 0;
            _uploads.Add(result.Index);
            _uploadBytes += Remaining(t);
        }
    }

    private static long Remaining(in Tracked t)
    {
        long bytes = 0;
        for (var i = t.UploadLevel; i < t.Upload!.Length; i++) bytes += t.Upload[i].Length;
        return bytes - (t.UploadRow > 0 ? t.Upload[t.UploadLevel].Length / RowsOf(t, out _) * (long)t.UploadRow : 0);
    }

    /// <summary>The rows of the level being uploaded that a part of it can start at: texel rows, or rows of 4×4 blocks (<paramref name="texelRows"/> 4).</summary>
    private static int RowsOf(in Tracked t, out int texelRows)
    {
        var (_, h) = TextureFormats.LevelSize(t.Width, t.Height, t.NextTop + t.UploadLevel);
        texelRows = GpuInterop.Device.Describe(t.Next).Format.IsBlockCompressed() ? 4 : 1;
        return (h + texelRows - 1) / texelRows;
    }

    /// <summary>
    /// Uploads waiting levels, oldest texture first, at most <paramref name="budget"/> bytes (at least one row). Off native
    /// Vulkan everything read goes up whole: the planner has capped the frame already. A texture with all its levels is swapped in.
    /// </summary>
    private void Upload(long budget)
    {
        if (_uploads.Count == 0 || !GpuInterop.HasDevice) return;
        var split = Native;
        var done = 0;
        var used = 0L;
        while (done < _uploads.Count)
        {
            ref var t = ref _tracked[_uploads[done]];
            var level = t.Upload![t.UploadLevel];
            var rows = RowsOf(t, out var texelRows);
            var row = level.Length / rows;
            var count = rows - t.UploadRow;
            if (split && count > (budget - used) / row)
            {
                count = (int)((budget - used) / row);
                if (count == 0 && used > 0) break;
                count = Math.Max(1, count);
            }
            var (w, h) = TextureFormats.LevelSize(t.Width, t.Height, t.NextTop + t.UploadLevel);
            var y = t.UploadRow * texelRows;
            GpuInterop.Upload(t.Next, new TextureRegion(0, y, w, Math.Min(h - y, count * texelRows), t.UploadLevel), level.AsSpan(row * t.UploadRow, row * count));
            used += (long)row * count;
            t.UploadRow += count;
            if (t.UploadRow < rows) break; // the frame's bytes are used up
            t.UploadRow = 0;
            if (++t.UploadLevel < t.Upload.Length) continue;
            t.Upload = null;
            Swap(_uploads[done++]);
        }
        _uploads.RemoveRange(0, done);
        _uploadBytes -= used;
        _bytesUploaded += used;
    }

    /// <summary>Puts a finished texture under the old one's handle, with copies of the old one's mips where it was given none; the old one is destroyed.</summary>
    private void Swap(int index)
    {
        ref var t = ref _tracked[index];
        var device = GpuInterop.Device;
        var old = Handle(t);
        var next = t.Next;
        t.Next = default;
        var top = _planner.Top(index);
        var native = Native;
        if (native)
        {
            var from = Math.Max(top, t.NextTop);
            Copier!.UploadMips(old, from - top, next, from - t.NextTop, t.Levels - from);
        }
        var sampler = device.TextureSampler(old);
        if (sampler.MipFilter != MipFilter.None) t.Mips = sampler.MipFilter; // it may have been set since
        sampler = sampler with { MipFilter = t.Levels - t.NextTop == 1 ? MipFilter.None : t.Mips };
        // A promotion starts where the old texture ended and fades to its finest mip.
        var start = native && t.NextTop < top && FadeSeconds > 0 && !Synchronous ? t.MinLodSet + top - t.NextTop : 0f;
        (t.MinLod, t.MinLodSet) = (start, start);
        device.SetTextureSampler(next, GpuInterop.Anisotropic(sampler) with { MinLod = start });
        if (t.Asset is { } asset)
        {
            asset.Handle = next;
            asset.Gpu = new TextureView(next, asset.Gpu.Width, asset.Gpu.Height); // the file's size: UVs don't change
            asset.TopLevel = t.NextTop;
        }
        else t.Model!.Native.Materials[t.Material].Maps[t.Map].Texture = next;
        if (GpuInterop.DetailTextures.Remove(old)) GpuInterop.DetailTextures.Add(next);
        GpuInterop.Destroy(old);
        _planner.Complete(index, t.NextTop, _now);
        t.Failed = false;
        _fades.Remove(index);
        if (start > 0f) StartFade(index, start, 0f);
    }

    // ---------------------------------------------------------------- fades

    private void StartFade(int index, float from, float to)
    {
        ref var t = ref _tracked[index];
        t.MinLod = from;
        t.FadeTo = to;
        t.FadeRate = Math.Abs(to - from) / (float)Math.Max(1e-3, FadeSeconds);
        if (!_fades.Contains(index)) _fades.Add(index);
    }

    /// <summary>
    /// Moves the fades on. Samplers change in quarter mips: too small a step to see, and few enough that the device's sampler
    /// cache stays small.
    /// </summary>
    private void Fade(float seconds)
    {
        for (var k = _fades.Count - 1; k >= 0; k--)
        {
            var index = _fades[k];
            ref var t = ref _tracked[index];
            var step = t.FadeRate * seconds;
            t.MinLod = t.MinLod < t.FadeTo ? Math.Min(t.FadeTo, t.MinLod + step) : Math.Max(t.FadeTo, t.MinLod - step);
            var set = MathF.Round(t.MinLod * 4f) / 4f;
            if (set != t.MinLodSet)
            {
                t.MinLodSet = set;
                var device = GpuInterop.Device;
                var handle = Handle(t);
                device.SetTextureSampler(handle, device.TextureSampler(handle) with { MinLod = set });
            }
            if (t.MinLod != t.FadeTo) continue;
            _fades.RemoveAt(k);
            if (t.DropTo >= 0) Drop(index);
        }
    }

    // ---------------------------------------------------------------- the debug switch

    /// <summary>
    /// The debug switch <c>YETI_DEBUG_TEXTURE_STREAMING</c>, for A/B runs of any game: comma-separated <c>on</c>, <c>off</c>,
    /// a budget in MiB, <c>sync</c> (<see cref="Synchronous"/>) and <c>log</c> (a line of <see cref="Stats"/> every second).
    /// It wins over the game's and the player's settings. Not a game setting.
    /// </summary>
    internal const string Variable = "YETI_DEBUG_TEXTURE_STREAMING";

    private bool? _switch;
    private long? _switchBudget;
    private bool _logStats;
    private long _logged = -1;

    /// <summary>Applies the value of <see cref="Variable"/>; null does nothing.</summary>
    internal void ApplySwitch(string? value)
    {
        foreach (var part in (value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (part is "on" or "off") _switch = part == "on";
            else if (part == "sync") Synchronous = true;
            else if (part == "log") _logStats = true;
            else if (int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var mib)) _switchBudget = (long)mib << 20;
            else _log.LogWarning("{Variable}: '{Part}' isn't on, off, sync, log or a budget in MiB.", Variable, part);
    }

    /// <summary>Logs <see cref="Stats"/> once a second with the debug switch's <c>log</c>.</summary>
    internal void LogStats(double now)
    {
        if (!_logStats || (long)now == _logged) return;
        _logged = (long)now;
        const double mib = 1 << 20;
        var s = Stats;
        _log.LogInformation("Texture streaming {State} at {Seconds} s: {Resident:F1} MiB resident of {Full:F1} in {Count} textures, {Wanted:F1} wanted, budget {Budget:F0}, bias {Bias:F2}, {Pending} pending, {Uploaded:F0} uploaded, {Read:F0} read",
            Enabled ? "on" : "off", _logged, s.ResidentBytes / mib, s.FullBytes / mib, s.Textures, s.WantedBytes / mib, s.BudgetBytes / mib,
            s.Bias, s.Pending, s.BytesUploaded / mib, BytesRead / mib);
    }
}

/// <summary>Runs <see cref="TextureStreaming"/> each frame in <c>First</c>, after the asset server has finished loads.</summary>
internal sealed class TextureStreamingSystem(TextureStreaming streaming) : GameSystem
{
    private Time? _time;

    protected override void OnAttach() => _time = App.Resources.Get<Time>();

    protected override void OnUpdate()
    {
        streaming.Update(_time!.RealElapsed);
        streaming.LogStats(_time.RealElapsed);
    }
}

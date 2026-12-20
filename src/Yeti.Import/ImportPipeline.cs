namespace Yeti.Import;

/// <summary>
/// The build-time import pipeline (docs/design/shipping-essentials.md 3.3): finds the processor for a source asset,
/// reads its sidecar settings, and returns the cached product or makes it. One pipeline serves every caller: the
/// publish step, Debug runs that use import products, and the editor's Reimport.
/// </summary>
/// <example>
/// <code>
/// var pipeline = new ImportPipeline(ImportCache.ForProject(projectDir))
///     .Add(new TextureProcessor(new TextureProcessorOptions { Compress = true }));
/// var result = pipeline.Import("assets/textures/rock.png");
/// // result.ProductPath is the cached rock.png.ktx2, or null when the PNG ships as it is.
/// </code>
/// </example>
/// <remarks>
/// <see cref="Import"/> is thread-safe once every processor is added, so a build can import many assets in parallel.
/// The pipeline never ships in a game: games reference <c>Yeti.Import</c> with <c>PrivateAssets="all"</c>.
/// </remarks>
public sealed class ImportPipeline
{
    private readonly List<IAssetProcessor> _processors = [];

    /// <summary>Creates a pipeline over <paramref name="cache"/>.</summary>
    public ImportPipeline(ImportCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        Cache = cache;
    }

    /// <summary>Where products are stored.</summary>
    public ImportCache Cache { get; }

    /// <summary>The settings every asset starts from, before its sidecar (default <see cref="ImportSettings.Default"/>).</summary>
    public ImportSettings Defaults { get; init; } = ImportSettings.Default;

    /// <summary>The largest source file imported, in bytes (default 512 MB); larger files fail with a clear error.</summary>
    public long MaxSourceBytes { get; init; } = 512L * 1024 * 1024;

    /// <summary>The registered processors.</summary>
    public IReadOnlyList<IAssetProcessor> Processors => _processors;

    /// <summary>Registers a processor. A later processor for the same extension wins.</summary>
    public ImportPipeline Add(IAssetProcessor processor)
    {
        ArgumentNullException.ThrowIfNull(processor);
        _processors.Add(processor);
        return this;
    }

    /// <summary>The processor for <paramref name="sourcePath"/>'s extension (case-insensitive), or null.</summary>
    public IAssetProcessor? FindProcessor(string sourcePath)
    {
        var extension = Path.GetExtension(sourcePath);
        for (var i = _processors.Count - 1; i >= 0; i--)
            foreach (var e in _processors[i].Extensions)
                if (string.Equals(e, extension, StringComparison.OrdinalIgnoreCase)) return _processors[i];
        return null;
    }

    /// <summary>The product file name of a source: the source name plus the product extension (<c>rock.png.ktx2</c>).</summary>
    public static string ProductName(string sourcePath, IAssetProcessor processor)
    {
        ArgumentNullException.ThrowIfNull(processor);
        return sourcePath + processor.ProductExtension;
    }

    /// <summary>The settings for a source: <see cref="Defaults"/>, overridden by its sidecar when there is one.</summary>
    /// <param name="sourcePath">The source file.</param>
    /// <param name="warnings">Receives sidecar problems; may be null.</param>
    public ImportSettings ReadSettings(string sourcePath, ICollection<string>? warnings = null)
    {
        var sidecar = ImportSettings.SidecarPath(sourcePath);
        if (!File.Exists(sidecar)) return Defaults;
        var bytes = File.ReadAllBytes(sidecar);
        if (bytes.Length > 64 * 1024)
        {
            warnings?.Add($"{Path.GetFileName(sidecar)} is larger than 64 KB; ignored");
            return Defaults;
        }
        return ImportSettings.ParseSidecar(bytes, Defaults, warnings);
    }

    /// <summary>
    /// Imports one source file: the cached product when there is one, else the processor's output, cached.
    /// </summary>
    /// <param name="sourcePath">The source file.</param>
    /// <param name="settings">Settings to use instead of the defaults and sidecar; null reads them.</param>
    /// <exception cref="FileNotFoundException">The source doesn't exist.</exception>
    /// <exception cref="InvalidDataException">The processor couldn't import it, or it is larger than <see cref="MaxSourceBytes"/>.</exception>
    public ImportResult Import(string sourcePath, ImportSettings? settings = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(sourcePath);
        var processor = FindProcessor(sourcePath);
        if (processor is null) return new ImportResult(sourcePath, null, false, "no processor for this file type", []);

        var warnings = new List<string>();
        settings ??= ReadSettings(sourcePath, warnings);
        var info = new FileInfo(sourcePath);
        if (!info.Exists) throw new FileNotFoundException($"Source asset {sourcePath} not found.", sourcePath);
        if (info.Length > MaxSourceBytes)
            throw new InvalidDataException($"{sourcePath} is {info.Length} bytes, over the import limit of {MaxSourceBytes} (ImportPipeline.MaxSourceBytes).");
        var source = File.ReadAllBytes(sourcePath);

        var key = ImportCache.ComputeKey(source, settings, processor);
        if (Cache.TryGet(key, processor.ProductExtension, out var cached))
            return new ImportResult(sourcePath, cached, true, null, warnings);

        var context = new ImportContext(sourcePath, source, settings, warnings);
        var result = processor.Process(context);
        if (result.Product is null) return new ImportResult(sourcePath, null, false, result.Note, warnings);
        var path = Cache.Store(key, processor.ProductExtension, result.Product);
        return new ImportResult(sourcePath, path, false, result.Note, warnings);
    }
}

/// <summary>The outcome of <see cref="ImportPipeline.Import"/>.</summary>
/// <param name="SourcePath">The source file.</param>
/// <param name="ProductPath">The cached product; null when the source ships as it is.</param>
/// <param name="FromCache">Whether the product was already cached (nothing was encoded).</param>
/// <param name="Note">What the processor chose, or why the source is used as it is; null for a cache hit.</param>
/// <param name="Warnings">Problems that didn't stop the import.</param>
public sealed record ImportResult(string SourcePath, string? ProductPath, bool FromCache, string? Note, IReadOnlyList<string> Warnings);

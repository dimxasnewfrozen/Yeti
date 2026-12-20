namespace Yeti.Import;

/// <summary>
/// Turns one kind of source asset into a product at import time: <c>.png</c> into <c>.ktx2</c>
/// (<see cref="TextureProcessor"/>), <c>.fbx</c> into <c>.glb</c> (<c>Yeti.Import.Fbx</c>). Register processors with
/// <see cref="ImportPipeline.Add"/>; a game may write its own.
/// </summary>
/// <remarks>
/// A processor must be deterministic: the same source bytes, settings and <see cref="CacheKey"/> give the same
/// product, because the product is cached under a hash of exactly those. Change <see cref="CacheKey"/> whenever the
/// output would change (a new version of the processor, or of an option it was constructed with).
/// </remarks>
public interface IAssetProcessor
{
    /// <summary>The source extensions handled, lower-case with the dot (<c>".png"</c>).</summary>
    IReadOnlyList<string> Extensions { get; }

    /// <summary>The product's extension, with the dot (<c>".ktx2"</c>). The product of <c>rock.png</c> is <c>rock.png.ktx2</c>.</summary>
    string ProductExtension { get; }

    /// <summary>
    /// Everything besides the source and its <see cref="ImportSettings"/> that changes the product: the processor's
    /// name, its version and its options, as text (<c>"texture/1;bc=on;min=64"</c>). Part of the cache key.
    /// </summary>
    string CacheKey { get; }

    /// <summary>Imports one source. Throw <see cref="InvalidDataException"/> for a file that can't be imported.</summary>
    ProcessResult Process(ImportContext context);
}

/// <summary>The input of one <see cref="IAssetProcessor.Process"/> call.</summary>
public sealed class ImportContext
{
    private readonly List<string> _warnings;

    /// <summary>Creates a context (the pipeline does this; tests and tools may too).</summary>
    /// <param name="sourcePath">The source file's path, for messages and to resolve side files.</param>
    /// <param name="source">The source file's bytes.</param>
    /// <param name="settings">The asset's settings (defaults plus sidecar).</param>
    /// <param name="warnings">Receives warnings; a new list when null.</param>
    public ImportContext(string sourcePath, ReadOnlyMemory<byte> source, ImportSettings settings, List<string>? warnings = null)
    {
        ArgumentNullException.ThrowIfNull(sourcePath);
        ArgumentNullException.ThrowIfNull(settings);
        SourcePath = sourcePath;
        Source = source;
        Settings = settings;
        _warnings = warnings ?? [];
    }

    /// <summary>The source file's path.</summary>
    public string SourcePath { get; }

    /// <summary>The source file's bytes.</summary>
    public ReadOnlyMemory<byte> Source { get; }

    /// <summary>The asset's import settings.</summary>
    public ImportSettings Settings { get; }

    /// <summary>The warnings reported so far.</summary>
    public IReadOnlyList<string> Warnings => _warnings;

    /// <summary>Reports a problem that doesn't stop the import (a dropped feature, a clamped value).</summary>
    public void Warn(string message) => _warnings.Add(message);
}

/// <summary>What a processor made of a source: a product, or a decision to use the source as it is.</summary>
public sealed class ProcessResult
{
    private ProcessResult(byte[]? product, string? note)
    {
        Product = product;
        Note = note;
    }

    /// <summary>The product's bytes; null when the source is used as it is.</summary>
    public byte[]? Product { get; }

    /// <summary>A short description of the choice made (<c>"BC7, 10 mips"</c>, or why the source is kept).</summary>
    public string? Note { get; }

    /// <summary>A product was made.</summary>
    public static ProcessResult Made(byte[] product, string? note = null) =>
        new(product ?? throw new ArgumentNullException(nameof(product)), note);

    /// <summary>No product: the source file ships as it is (an uncompressed texture, for example).</summary>
    public static ProcessResult UseSource(string reason) => new(null, reason);
}

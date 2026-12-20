using System.Security.Cryptography;
using System.Text;

namespace Yeti.Import;

/// <summary>
/// The import cache: products stored under a SHA-256 of what made them (docs/design/shipping-essentials.md 3.3), in
/// <c>&lt;project&gt;/.yeti/import-cache/&lt;hash&gt;&lt;ext&gt;</c> by default. Shared by every caller (publish,
/// Debug runs, the editor), safe to share between machines (a CI cache, a team drive), and safe to delete.
/// </summary>
/// <remarks>
/// The key covers the source bytes, the asset's <see cref="ImportSettings"/>, the processor's
/// <see cref="IAssetProcessor.CacheKey"/> and the cache format version, so editing any of them re-imports, and
/// renaming or moving a source doesn't. Writes are atomic (a temporary file moved into place), so parallel imports and
/// interrupted builds never leave a partial product behind.
/// </remarks>
public sealed class ImportCache
{
    /// <summary>Bumped when the key scheme changes, which invalidates every cached product.</summary>
    public const int FormatVersion = 1;

    /// <summary>The default cache folder inside a project: <c>.yeti/import-cache</c>.</summary>
    public const string DefaultFolder = ".yeti/import-cache";

    /// <summary>Creates a cache in <paramref name="root"/> (created on the first store).</summary>
    public ImportCache(string root)
    {
        ArgumentException.ThrowIfNullOrEmpty(root);
        Root = Path.GetFullPath(root);
    }

    /// <summary>The cache for a project folder: <c>&lt;projectDirectory&gt;/.yeti/import-cache</c>.</summary>
    public static ImportCache ForProject(string projectDirectory) => new(Path.Combine(projectDirectory, DefaultFolder));

    /// <summary>The absolute cache folder.</summary>
    public string Root { get; }

    /// <summary>The cache key of a source: lower-case hex SHA-256 of the format version, processor key, settings and bytes.</summary>
    public static string ComputeKey(ReadOnlySpan<byte> source, ImportSettings settings, IAssetProcessor processor)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(processor);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var header = $"yeti-import/{FormatVersion}\n{processor.CacheKey}\n{processor.ProductExtension}\n{settings.ToKeyText()}\n";
        hash.AppendData(Encoding.UTF8.GetBytes(header));
        hash.AppendData(source);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>Where the product with <paramref name="key"/> is stored.</summary>
    /// <param name="key">A key from <see cref="ComputeKey"/>.</param>
    /// <param name="extension">The product extension, with the dot.</param>
    /// <exception cref="ArgumentException">The key isn't a 64-digit hex string, or the extension isn't a plain <c>.ext</c>.</exception>
    public string GetPath(string key, string extension)
    {
        if (key is null || key.Length != 64 || !key.All(char.IsAsciiHexDigitLower))
            throw new ArgumentException("A cache key is 64 lower-case hex digits.", nameof(key));
        if (extension is null || extension.Length < 2 || extension[0] != '.' || !extension.Skip(1).All(char.IsAsciiLetterOrDigit))
            throw new ArgumentException($"'{extension}' is not a plain file extension.", nameof(extension));
        return Path.Combine(Root, key + extension);
    }

    /// <summary>Whether a product is cached; <paramref name="path"/> is where it is.</summary>
    public bool TryGet(string key, string extension, out string path)
    {
        path = GetPath(key, extension);
        return File.Exists(path);
    }

    /// <summary>Stores a product atomically and returns its path. An existing product with the same key is replaced.</summary>
    public string Store(string key, string extension, ReadOnlySpan<byte> product)
    {
        var path = GetPath(key, extension);
        Directory.CreateDirectory(Root);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(product);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
        return path;
    }

    /// <summary>Deletes every cached product (the folder itself stays).</summary>
    public void Clear()
    {
        if (!Directory.Exists(Root)) return;
        foreach (var file in Directory.EnumerateFiles(Root)) File.Delete(file);
    }
}

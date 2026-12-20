using System.Collections.Concurrent;
using Yeti.Assets;

namespace Yeti.Import.Fbx;

/// <summary>
/// Runtime FBX, opt-in (docs/design/shipping-essentials.md 4.1): a file provider that serves <c>model.fbx.glb</c> by
/// converting <c>model.fbx</c> on first read, for games that load FBX files at run time (mods, user content). Every
/// other path goes to the inner provider unchanged.
/// </summary>
/// <example>
/// <code>
/// new AppConfig { Assets = new AssetConfig { Files = new FbxRuntimeFiles(DiskFileProvider.Instance) } };
/// var hero = models.Load("mods/hero.fbx.glb"); // converted from mods/hero.fbx
/// </code>
/// </example>
/// <remarks>
/// <para>
/// <b>What ships:</b> a game that uses this references <c>Yeti.Import.Fbx</c> normally (not <c>PrivateAssets="all"</c>),
/// so the converter and its native library (<c>yeti_fbx</c>, ufbx under MIT) ship with it. Games that only import FBX
/// at build time don't use this class and ship neither.
/// </para>
/// <para>
/// Conversions are cached in memory by path, and dropped when the FBX file changes (hot reload reports the
/// <c>.fbx.glb</c> path too). The files are untrusted, so <see cref="Options"/> bounds every count, and a bad file
/// fails its own load with <see cref="InvalidDataException"/>.
/// </para>
/// </remarks>
public sealed class FbxRuntimeFiles : IFileProvider
{
    /// <summary>The suffix that asks for a conversion: <c>.fbx.glb</c>.</summary>
    public const string Suffix = ".fbx.glb";

    private readonly IFileProvider _inner;
    private readonly ConcurrentDictionary<string, byte[]> _converted = new(StringComparer.Ordinal);

    /// <summary>Wraps <paramref name="inner"/> (the disk, an asset pack, a layered provider).</summary>
    /// <param name="inner">Where the FBX files are read from.</param>
    /// <param name="options">Conversion limits; the defaults when null.</param>
    /// <param name="settings">Frame rate and scale for every conversion; the defaults when null.</param>
    public FbxRuntimeFiles(IFileProvider inner, FbxImportOptions? options = null, ImportSettings? settings = null)
    {
        ArgumentNullException.ThrowIfNull(inner);
        _inner = inner;
        Options = options ?? new FbxImportOptions();
        Settings = settings ?? ImportSettings.Default;
    }

    /// <summary>The conversion limits.</summary>
    public FbxImportOptions Options { get; }

    /// <summary>The settings every conversion uses.</summary>
    public ImportSettings Settings { get; }

    private static bool IsConverted(string path, out string source)
    {
        if (path.EndsWith(Suffix, StringComparison.OrdinalIgnoreCase))
        {
            source = path[..^4]; // strip ".glb"
            return true;
        }
        source = "";
        return false;
    }

    /// <inheritdoc/>
    public bool Exists(string path) =>
        _inner.Exists(path) || (IsConverted(path, out var source) && _inner.Exists(source));

    /// <inheritdoc/>
    public Stream OpenRead(string path) => new MemoryStream(ReadAllBytes(path), writable: false);

    /// <inheritdoc/>
    public byte[] ReadAllBytes(string path)
    {
        if (!IsConverted(path, out var source) || _inner.Exists(path)) return _inner.ReadAllBytes(path);
        if (_converted.TryGetValue(path, out var cached)) return cached;
        var fbx = _inner.ReadAllBytes(source);
        var glb = FbxConverter.ConvertToGlb(fbx, Settings, Options);
        _converted[path] = glb;
        return glb;
    }

    /// <inheritdoc/>
    public IEnumerable<string> EnumerateFiles(string directory, bool recursive = true) => _inner.EnumerateFiles(directory, recursive);

    /// <inheritdoc/>
    public IDisposable? Watch(string directory, Action<string> changed, Action<Exception>? error = null) =>
        _inner.Watch(directory, path =>
        {
            changed(path);
            if (path.EndsWith(".fbx", StringComparison.OrdinalIgnoreCase))
            {
                var product = path + ".glb";
                _converted.TryRemove(product, out _);
                changed(product);
            }
        }, error);
}

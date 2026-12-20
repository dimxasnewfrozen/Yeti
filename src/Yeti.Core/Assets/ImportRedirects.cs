using System.Text.Json;

namespace Yeti.Assets;

/// <summary>
/// The import redirect manifest (M21 CT2; docs/design/shipping-essentials.md 3.3): <c>&lt;root&gt;/.yeti/imports.json</c>,
/// written by <c>yeti-import</c> when it publishes import products, maps a source asset to the product that replaces
/// it, e.g. <c>textures/rock.png</c> → <c>textures/rock.png.ktx2</c>. The asset's key stays the source path (scenes,
/// handles, hot reload and renames keep using it); only the file a load reads changes.
/// </summary>
/// <remarks>
/// Format: <c>{ "version": 1, "redirects": { "&lt;source&gt;": "&lt;product&gt;", ... } }</c>, both paths relative to the
/// asset root with forward slashes. A product must stay inside the root. A missing manifest means no redirects (dev
/// runs load their sources); a malformed one is logged and ignored. Read once, the first time a load starts.
/// </remarks>
internal sealed class ImportRedirects
{
    /// <summary>The manifest's path relative to the asset root.</summary>
    public const string ManifestPath = ".yeti/imports.json";

    /// <summary>The manifest version this reader understands.</summary>
    public const int Version = 1;

    private readonly Dictionary<string, string> _byKey;

    private ImportRedirects(Dictionary<string, string> byKey) => _byKey = byKey;

    /// <summary>No redirects.</summary>
    public static ImportRedirects None { get; } = new(new Dictionary<string, string>(AssetServer.PathComparer));

    /// <summary>How many sources are redirected.</summary>
    public int Count => _byKey.Count;

    /// <summary>The full path to read for an asset at <paramref name="fullPath"/>: its product's, or itself.</summary>
    public string Resolve(string fullPath) =>
        _byKey.Count > 0 && _byKey.TryGetValue(AssetServer.ToKey(fullPath), out var product) ? product : fullPath;

    /// <summary>
    /// Reads the manifest under <paramref name="root"/> from <paramref name="files"/>; <see cref="None"/> when there is
    /// none. <paramref name="warn"/> gets a message for a malformed manifest or entry, which is then ignored.
    /// </summary>
    public static ImportRedirects Load(IFileProvider files, string root, Action<string> warn)
    {
        var manifest = Path.Combine(root, ManifestPath);
        try
        {
            if (!files.Exists(manifest)) return None;
            return Parse(files.ReadAllBytes(manifest), root, warn);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            warn($"Could not read the import manifest {manifest}: {e.Message}; sources are loaded instead.");
            return None;
        }
    }

    /// <summary>Parses manifest bytes (see the remarks) for an asset root.</summary>
    public static ImportRedirects Parse(ReadOnlySpan<byte> json, string root, Action<string> warn)
    {
        var map = new Dictionary<string, string>(AssetServer.PathComparer);
        try
        {
            using var doc = JsonDocument.Parse(json.ToArray());
            var top = doc.RootElement;
            if (top.ValueKind != JsonValueKind.Object || !top.TryGetProperty("version", out var version) || !version.TryGetInt32(out var v) || v != Version)
            {
                warn($"The import manifest {ManifestPath} isn't version {Version}; sources are loaded instead.");
                return None;
            }
            if (!top.TryGetProperty("redirects", out var redirects) || redirects.ValueKind != JsonValueKind.Object) return None;
            var fullRoot = Path.GetFullPath(root);
            foreach (var entry in redirects.EnumerateObject())
            {
                if (entry.Value.ValueKind != JsonValueKind.String || entry.Value.GetString() is not { Length: > 0 } product || entry.Name.Length == 0)
                {
                    warn($"The import manifest's entry '{entry.Name}' has no product path; it is ignored.");
                    continue;
                }
                var source = Path.GetFullPath(entry.Name, fullRoot);
                var target = Path.GetFullPath(product, fullRoot);
                if (!AssetLoadContext.IsInside(source, fullRoot) || !AssetLoadContext.IsInside(target, fullRoot))
                {
                    warn($"The import manifest's entry '{entry.Name}' → '{product}' leaves the asset folder; it is ignored.");
                    continue;
                }
                map[AssetServer.ToKey(source)] = target;
            }
        }
        catch (JsonException e)
        {
            warn($"The import manifest {ManifestPath} is not valid JSON ({e.Message}); sources are loaded instead.");
            return None;
        }
        return map.Count == 0 ? None : new ImportRedirects(map);
    }
}

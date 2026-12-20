namespace Yeti.Import.Tool;

/// <summary>A processor limited to some of another processor's extensions (the texture processor without JPEG and TGA).</summary>
internal sealed class ExtensionFilter(IAssetProcessor inner, IReadOnlyCollection<string> excluded) : IAssetProcessor
{
    private readonly string[] _extensions = [.. inner.Extensions.Where(e => !excluded.Contains(e, StringComparer.OrdinalIgnoreCase))];

    public IReadOnlyList<string> Extensions => _extensions;

    public string ProductExtension => inner.ProductExtension;

    public string CacheKey => inner.CacheKey;

    public ProcessResult Process(ImportContext context) => inner.Process(context);
}

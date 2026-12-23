namespace Yeti.Backend;

/// <summary>Which image files load as textures, for the loader and for the tools that list or pick them.</summary>
internal static class ImageFiles
{
    /// <summary>The extensions that decode, lower case with the dot (a KTX2 file isn't decoded: it holds its levels).</summary>
    public static readonly string[] Loadable = [".png", ".jpg", ".jpeg", ".bmp", ".gif", ".qoi"];

    /// <summary>Well-known image extensions that don't, which get a clear message instead of "not an image".</summary>
    public static readonly string[] Unsupported = [".tga", ".hdr", ".psd", ".pic", ".ppm", ".pgm"];

    /// <summary>Whether the file at <paramref name="path"/> loads, by its extension.</summary>
    public static bool IsLoadable(string path) => Has(Loadable, path);

    /// <summary>Why the file at <paramref name="path"/> doesn't load, if it is a known kind of image that can't; else null.</summary>
    public static string? WhyUnsupported(string path) => Has(Unsupported, path)
        ? $"{Path.GetExtension(path).TrimStart('.').ToUpperInvariant()} images aren't supported. Save it as PNG or JPG."
        : null;

    private static bool Has(string[] extensions, string path)
    {
        var extension = Path.GetExtension(path.AsSpan());
        foreach (var e in extensions)
            if (extension.Equals(e, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
}

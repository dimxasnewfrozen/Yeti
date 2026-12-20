using System.Globalization;
using BCnEncoder.Encoder;
using BCnEncoder.Shared;

namespace Yeti.Import;

/// <summary>A decoded image: RGBA8 rows, top row first.</summary>
/// <param name="Width">Width in pixels.</param>
/// <param name="Height">Height in pixels.</param>
/// <param name="Rgba">Width × height × 4 bytes.</param>
public sealed record DecodedImage(int Width, int Height, byte[] Rgba);

/// <summary>
/// Decodes image files for the <see cref="TextureProcessor"/>. The processor reads PNG itself; supply a decoder for
/// other formats (JPEG, TGA, BMP), for example the client backend's.
/// </summary>
public interface ITextureDecoder
{
    /// <summary>Decodes <paramref name="data"/>; false with a reason when the format isn't supported or the file is bad.</summary>
    /// <param name="data">The file's bytes.</param>
    /// <param name="extension">The file extension, lower-case with the dot.</param>
    /// <param name="image">The image when decoding succeeded.</param>
    /// <param name="error">Why it failed.</param>
    bool TryDecode(ReadOnlySpan<byte> data, string extension, out DecodedImage? image, out string? error);
}

/// <summary>The project-wide options of a <see cref="TextureProcessor"/>.</summary>
public sealed record TextureProcessorOptions
{
    /// <summary>
    /// Whether textures are compressed when their settings say <see cref="TextureCompression.Auto"/> (default true).
    /// The MSBuild property <c>YetiTextureCompression</c> (<c>bc</c> or <c>none</c>) sets it: the 3D template uses
    /// <c>bc</c>, the 2D template <c>none</c>, because block compression smears pixel art.
    /// </summary>
    public bool Compress { get; init; } = true;

    /// <summary>
    /// Under <see cref="TextureCompression.Auto"/>, textures smaller than this on either side stay uncompressed
    /// (default 64; the MSBuild property <c>YetiTextureMinSize</c>). An explicit format in a sidecar still applies.
    /// </summary>
    public int MinSize { get; init; } = 64;

    /// <summary>The largest texture side accepted (default 16384).</summary>
    public int MaxSize { get; init; } = 16384;

    /// <summary>Decodes formats other than PNG; null means only PNG is processed and other files ship as they are.</summary>
    public ITextureDecoder? Decoder { get; init; }
}

/// <summary>
/// Encodes textures into block-compressed KTX2 files (BC7, BC5, BC4 or BC1, with mips) at import time
/// (docs/design/shipping-essentials.md 3.3), with BCnEncoder.Net. Each texture is either compressed or left as its
/// source file, as <see cref="Choose"/> decides from its settings and size.
/// </summary>
public sealed class TextureProcessor : IAssetProcessor
{
    /// <summary>The processor version, part of every texture's cache key. Bump it when the output changes.</summary>
    public const int Version = 1;

    private static readonly string[] SourceExtensions = [".png", ".jpg", ".jpeg", ".tga", ".bmp"];

    /// <summary>Creates the processor with <paramref name="options"/> (defaults when null).</summary>
    public TextureProcessor(TextureProcessorOptions? options = null)
    {
        Options = options ?? new TextureProcessorOptions();
        if (Options.MinSize < 0) throw new ArgumentOutOfRangeException(nameof(options), "MinSize can't be negative.");
        if (Options.MaxSize < 1) throw new ArgumentOutOfRangeException(nameof(options), "MaxSize must be positive.");
    }

    /// <summary>The project-wide options.</summary>
    public TextureProcessorOptions Options { get; }

    /// <inheritdoc/>
    public IReadOnlyList<string> Extensions => SourceExtensions;

    /// <inheritdoc/>
    public string ProductExtension => ".ktx2";

    /// <inheritdoc/>
    public string CacheKey => string.Create(CultureInfo.InvariantCulture,
        $"texture/{Version};bcn=BCnEncoder.Net-2.3.0;compress={Options.Compress};min={Options.MinSize}");

    /// <summary>
    /// The format a texture of this size gets with these settings: the explicit compression when the settings name
    /// one; under <see cref="TextureCompression.Auto"/>, <see cref="TextureCompression.None"/> when
    /// <see cref="TextureProcessorOptions.Compress"/> is off or a side is under <see cref="TextureProcessorOptions.MinSize"/>,
    /// else BC5 for normal maps, BC4 for masks and BC7 for colour.
    /// </summary>
    public TextureCompression Choose(ImportSettings settings, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.Compression != TextureCompression.Auto) return settings.Compression;
        if (!Options.Compress || width < Options.MinSize || height < Options.MinSize) return TextureCompression.None;
        return settings.Usage switch
        {
            TextureUsage.Normal => TextureCompression.Bc5,
            TextureUsage.Mask => TextureCompression.Bc4,
            _ => TextureCompression.Bc7,
        };
    }

    /// <inheritdoc/>
    public ProcessResult Process(ImportContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var settings = context.Settings;
        // Explicitly uncompressed: no need to decode at all.
        if (settings.Compression == TextureCompression.None) return ProcessResult.UseSource("compression is none");
        if (!Options.Compress && settings.Compression == TextureCompression.Auto)
            return ProcessResult.UseSource("texture compression is off for the project");

        var image = Decode(context);
        if (image is null) return ProcessResult.UseSource($"no decoder for {Path.GetExtension(context.SourcePath)}; it ships as it is");

        var format = Choose(settings, image.Width, image.Height);
        if (format == TextureCompression.None)
            return ProcessResult.UseSource($"{image.Width}x{image.Height} is under the {Options.MinSize} px minimum; it ships uncompressed");

        var levels = Encode(image, format, settings);
        var ktx = Ktx2Writer.Write(format, settings.Srgb, image.Width, image.Height, levels, settings.Usage, "Yeti.Import " + CacheKey);
        return ProcessResult.Made(ktx, string.Create(CultureInfo.InvariantCulture,
            $"{format.ToString().ToUpperInvariant()}, {image.Width}x{image.Height}, {levels.Length} mip level(s)"));
    }

    private DecodedImage? Decode(ImportContext context)
    {
        var data = context.Source.Span;
        if (PngDecoder.IsPng(data)) return PngDecoder.Decode(data, Options.MaxSize);
        if (Options.Decoder is null) return null;
        var extension = Path.GetExtension(context.SourcePath).ToLowerInvariant();
        if (!Options.Decoder.TryDecode(data, extension, out var image, out var error) || image is null)
            throw new InvalidDataException($"{context.SourcePath}: {error ?? "the image couldn't be decoded"}");
        if (image.Width <= 0 || image.Height <= 0 || image.Width > Options.MaxSize || image.Height > Options.MaxSize
            || image.Rgba.LongLength != (long)image.Width * image.Height * 4)
            throw new InvalidDataException($"{context.SourcePath}: the decoder returned a {image.Width}x{image.Height} image with {image.Rgba.LongLength} bytes, or it exceeds {Options.MaxSize} px");
        return image;
    }

    /// <summary>Encodes every level, full size first: the full mip chain down to 1x1, or only level 0.</summary>
    internal static byte[][] Encode(DecodedImage image, TextureCompression format, ImportSettings settings)
    {
        var mipCount = settings.Mips ? FullMipCount(image.Width, image.Height) : 1;
        if (format == TextureCompression.None) return Rgba8Levels(image, mipCount);
        var encoder = new BcEncoder(format switch
        {
            TextureCompression.Bc7 => CompressionFormat.Bc7,
            TextureCompression.Bc5 => CompressionFormat.Bc5,
            TextureCompression.Bc4 => CompressionFormat.Bc4,
            TextureCompression.Bc1 => CompressionFormat.Bc1WithAlpha,
            _ => throw new ArgumentOutOfRangeException(nameof(format)),
        });
        encoder.OutputOptions.GenerateMipMaps = settings.Mips;
        encoder.OutputOptions.MaxMipMapLevel = mipCount;
        encoder.OutputOptions.Quality = settings.Quality switch
        {
            TextureQuality.Fast => CompressionQuality.Fast,
            TextureQuality.Best => CompressionQuality.BestQuality,
            _ => CompressionQuality.Balanced,
        };
        var levels = encoder.EncodeToRawBytes(image.Rgba, image.Width, image.Height, PixelFormat.Rgba32);
        if (levels.Length != mipCount)
            throw new InvalidOperationException($"The encoder made {levels.Length} mip levels; {mipCount} expected.");
        return levels;
    }

    /// <summary>The number of levels from <paramref name="width"/> x <paramref name="height"/> down to 1x1.</summary>
    public static int FullMipCount(int width, int height) => 1 + (int)Math.Floor(Math.Log2(Math.Max(width, height)));

    private static byte[][] Rgba8Levels(DecodedImage image, int count)
    {
        // Box-filtered RGBA8 mips, for tests and for a future uncompressed KTX2 tier.
        var levels = new byte[count][];
        levels[0] = image.Rgba;
        int w = image.Width, h = image.Height;
        for (var i = 1; i < count; i++)
        {
            int nw = Math.Max(1, w / 2), nh = Math.Max(1, h / 2);
            var src = levels[i - 1];
            var dst = new byte[nw * nh * 4];
            for (var y = 0; y < nh; y++)
                for (var x = 0; x < nw; x++)
                    for (var c = 0; c < 4; c++)
                    {
                        int x0 = Math.Min(x * 2, w - 1), x1 = Math.Min(x * 2 + 1, w - 1), y0 = Math.Min(y * 2, h - 1), y1 = Math.Min(y * 2 + 1, h - 1);
                        var sum = src[(y0 * w + x0) * 4 + c] + src[(y0 * w + x1) * 4 + c] + src[(y1 * w + x0) * 4 + c] + src[(y1 * w + x1) * 4 + c];
                        dst[(y * nw + x) * 4 + c] = (byte)((sum + 2) / 4);
                    }
            levels[i] = dst;
            (w, h) = (nw, nh);
        }
        return levels;
    }
}

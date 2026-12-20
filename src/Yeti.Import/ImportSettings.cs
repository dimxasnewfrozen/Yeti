using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Yeti.Import;

/// <summary>Which block compression a texture is encoded with (docs/design/shipping-essentials.md 3.2).</summary>
public enum TextureCompression
{
    /// <summary>Let the texture processor choose: <see cref="Bc7"/> for colour, <see cref="Bc5"/> for normal maps,
    /// <see cref="Bc4"/> for masks, or <see cref="None"/> when compression is off for the project or the texture is
    /// smaller than <see cref="TextureProcessorOptions.MinSize"/>.</summary>
    Auto,

    /// <summary>Not compressed: the source file is used as it is (no product).</summary>
    None,

    /// <summary>BC7 (BPTC): RGBA colour, 1 byte per texel.</summary>
    Bc7,

    /// <summary>BC5 (RGTC2): two channels (red and green), for tangent-space normal maps; 1 byte per texel.</summary>
    Bc5,

    /// <summary>BC4 (RGTC1): one channel (red), for masks, heights and roughness; half a byte per texel.</summary>
    Bc4,

    /// <summary>BC1 (S3TC) with 1-bit alpha: a low-budget tier for opaque colour; half a byte per texel.</summary>
    Bc1,
}

/// <summary>What a texture holds, which picks its format under <see cref="TextureCompression.Auto"/>.</summary>
public enum TextureUsage
{
    /// <summary>Colour (albedo, UI, sprites): BC7.</summary>
    Color,

    /// <summary>A tangent-space normal map (X in red, Y in green): BC5. Model processors mark the textures they use as normal maps.</summary>
    Normal,

    /// <summary>A single-channel mask in red (height, roughness, occlusion): BC4.</summary>
    Mask,
}

/// <summary>How hard the texture encoder searches; slower is closer to the source.</summary>
public enum TextureQuality
{
    /// <summary>Fastest; fine for iteration.</summary>
    Fast,

    /// <summary>The default: a good balance of quality and time.</summary>
    Balanced,

    /// <summary>The slowest search; for final builds where import time doesn't matter (the cache keeps the result).</summary>
    Best,
}

/// <summary>
/// The import settings of one source asset: the project's defaults, overridden by the asset's sidecar file
/// <c>&lt;file&gt;.import.json</c> (docs/design/shipping-essentials.md 3.3). Every value is part of the cache key, so
/// changing a setting re-imports the asset.
/// </summary>
/// <remarks>
/// <para>A sidecar is a JSON object with any of these keys (all optional, case-insensitive):</para>
/// <code>
/// { "compression": "auto|none|bc7|bc5|bc4|bc1", "mips": true, "srgb": false, "usage": "color|normal|mask",
///   "quality": "fast|balanced|best", "frameRate": 30, "scale": 1 }
/// </code>
/// <para>Unknown keys and bad values are reported as warnings and ignored, so a typo never fails a build.</para>
/// </remarks>
public sealed record ImportSettings
{
    /// <summary>The settings every asset starts from.</summary>
    public static ImportSettings Default { get; } = new();

    /// <summary>The texture's block compression; <see cref="TextureCompression.Auto"/> (the default) lets the processor choose.</summary>
    public TextureCompression Compression { get; init; } = TextureCompression.Auto;

    /// <summary>Whether the texture gets a full mip chain (default true). Mips come from the file, never generated at load.</summary>
    public bool Mips { get; init; } = true;

    /// <summary>
    /// Whether the texture's colours are sRGB-encoded (default false). Recorded in the KTX2 file (its format and
    /// transfer function) for physically based shading; today's gamma-space shading uploads both kinds the same way.
    /// </summary>
    public bool Srgb { get; init; }

    /// <summary>What the texture holds (default <see cref="TextureUsage.Color"/>), which picks the format under
    /// <see cref="TextureCompression.Auto"/>.</summary>
    public TextureUsage Usage { get; init; } = TextureUsage.Color;

    /// <summary>The texture encoder's effort (default <see cref="TextureQuality.Balanced"/>).</summary>
    public TextureQuality Quality { get; init; } = TextureQuality.Balanced;

    /// <summary>The frame rate model animations are sampled at; null (the default) uses the file's own rate, or 30.</summary>
    public double? FrameRate { get; init; }

    /// <summary>A uniform scale applied to an imported model on top of its unit conversion (default 1).</summary>
    public float Scale { get; init; } = 1f;

    /// <summary>The sidecar file of a source asset: <c>&lt;file&gt;.import.json</c>.</summary>
    public static string SidecarPath(string sourcePath) => sourcePath + SidecarSuffix;

    /// <summary>The suffix of sidecar files, <c>.import.json</c>.</summary>
    public const string SidecarSuffix = ".import.json";

    /// <summary>
    /// Reads a sidecar over <paramref name="defaults"/>. Malformed JSON, unknown keys and bad values add a message to
    /// <paramref name="warnings"/> and keep the default for that key.
    /// </summary>
    /// <param name="json">The sidecar's bytes (UTF-8).</param>
    /// <param name="defaults">The settings the sidecar overrides.</param>
    /// <param name="warnings">Receives one message per problem; may be null.</param>
    public static ImportSettings ParseSidecar(ReadOnlySpan<byte> json, ImportSettings defaults, ICollection<string>? warnings = null)
    {
        ArgumentNullException.ThrowIfNull(defaults);
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json.ToArray(), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true, MaxDepth = 8 });
        }
        catch (JsonException e)
        {
            warnings?.Add($"sidecar is not valid JSON ({e.Message}); using the defaults");
            return defaults;
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                warnings?.Add("sidecar must be a JSON object; using the defaults");
                return defaults;
            }
            var result = defaults;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                var value = property.Value;
                switch (property.Name.ToLowerInvariant())
                {
                    case "compression":
                        if (TryEnum<TextureCompression>(value, out var compression)) result = result with { Compression = compression };
                        else Bad(property.Name, "auto, none, bc7, bc5, bc4 or bc1");
                        break;
                    case "mips":
                        if (value.ValueKind is JsonValueKind.True or JsonValueKind.False) result = result with { Mips = value.GetBoolean() };
                        else Bad(property.Name, "true or false");
                        break;
                    case "srgb":
                        if (value.ValueKind is JsonValueKind.True or JsonValueKind.False) result = result with { Srgb = value.GetBoolean() };
                        else Bad(property.Name, "true or false");
                        break;
                    case "usage":
                        if (TryEnum<TextureUsage>(value, out var usage)) result = result with { Usage = usage };
                        else Bad(property.Name, "color, normal or mask");
                        break;
                    case "quality":
                        if (TryEnum<TextureQuality>(value, out var quality)) result = result with { Quality = quality };
                        else Bad(property.Name, "fast, balanced or best");
                        break;
                    case "framerate":
                        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var rate) && rate > 0 && rate <= 1000)
                            result = result with { FrameRate = rate };
                        else Bad(property.Name, "a number of frames per second in (0, 1000]");
                        break;
                    case "scale":
                        if (value.ValueKind == JsonValueKind.Number && value.TryGetSingle(out var scale) && float.IsFinite(scale) && scale > 0)
                            result = result with { Scale = scale };
                        else Bad(property.Name, "a positive number");
                        break;
                    default:
                        warnings?.Add($"unknown sidecar key '{property.Name}' ignored");
                        break;
                }
            }
            return result;
        }

        void Bad(string key, string expected) => warnings?.Add($"sidecar '{key}' must be {expected}; using the default");
    }

    private static bool TryEnum<T>(JsonElement value, out T result) where T : struct, Enum
    {
        result = default;
        if (value.ValueKind != JsonValueKind.String) return false;
        var text = value.GetString();
        // "best" is the sidecar's word for TextureQuality.Best; numbers are refused (Enum.TryParse would take "3").
        return !string.IsNullOrEmpty(text) && !char.IsDigit(text[0]) && text[0] != '-'
            && Enum.TryParse(text, ignoreCase: true, out result) && Enum.IsDefined(result);
    }

    /// <summary>A canonical, culture-invariant text of every setting, for cache keys.</summary>
    internal string ToKeyText()
    {
        var b = new StringBuilder();
        b.Append("compression=").Append(Compression).Append(";mips=").Append(Mips).Append(";srgb=").Append(Srgb)
            .Append(";usage=").Append(Usage).Append(";quality=").Append(Quality)
            .Append(";frameRate=").Append(FrameRate?.ToString("R", CultureInfo.InvariantCulture) ?? "file")
            .Append(";scale=").Append(Scale.ToString("R", CultureInfo.InvariantCulture));
        return b.ToString();
    }
}

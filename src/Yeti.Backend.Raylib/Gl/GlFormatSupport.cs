namespace Yeti.Backend.Raylib;

/// <summary>
/// Which block-compressed formats the GL device can create (M21 CT1; docs/design/shipping-essentials.md 3.2), decided
/// once from the context's version and extension list:
/// <list type="bullet">
/// <item>BC4/BC5 (RGTC) are core since GL 3.0, so every GL 3.3 context has them.</item>
/// <item>BC7 (BPTC) is core only from GL 4.2; below that it needs <c>GL_ARB_texture_compression_bptc</c>, which every
/// DX11-class desktop driver exposes (old Mesa drivers on Intel may not).</item>
/// <item>BC1 (S3TC) is never core: <c>GL_EXT_texture_compression_s3tc</c>.</item>
/// </list>
/// Without the compressed upload entry points nothing compressed is supported. Where a format is missing, loaders decode
/// it on the CPU (bcdec) and upload RGBA8.
/// </summary>
/// <param name="Bc1">BC1 textures can be created.</param>
/// <param name="Rgtc">BC4 and BC5 textures can be created.</param>
/// <param name="Bc7">BC7 textures can be created.</param>
internal readonly record struct GlFormatSupport(bool Bc1, bool Rgtc, bool Bc7)
{
    /// <summary>The extension that adds BC7 below GL 4.2.</summary>
    public const string BptcExtension = "GL_ARB_texture_compression_bptc";

    /// <summary>The extension that adds BC1.</summary>
    public const string S3tcExtension = "GL_EXT_texture_compression_s3tc";

    /// <summary>
    /// Decides support for a GL <paramref name="major"/>.<paramref name="minor"/> context with
    /// <paramref name="extensions"/>; <paramref name="compressedUploads"/> says whether
    /// <c>glCompressedTexImage2D</c>/<c>glCompressedTexSubImage2D</c> were found.
    /// </summary>
    public static GlFormatSupport Decide(int major, int minor, IReadOnlySet<string> extensions, bool compressedUploads)
    {
        if (!compressedUploads) return default;
        var gl42 = major > 4 || (major == 4 && minor >= 2);
        return new GlFormatSupport(
            Bc1: extensions.Contains(S3tcExtension),
            Rgtc: major >= 3,
            Bc7: gl42 || extensions.Contains(BptcExtension));
    }

    /// <summary>Whether <paramref name="format"/> can be created: every uncompressed format, and the compressed ones decided above.</summary>
    public bool Supports(TextureFormat format) => format switch
    {
        TextureFormat.None or TextureFormat.R8Uint => false, // R8Uint: the native device's shading-rate images (M23b B4)
        TextureFormat.Bc1 => Bc1,
        TextureFormat.Bc4 or TextureFormat.Bc5 => Rgtc,
        TextureFormat.Bc7 => Bc7,
        _ => true,
    };
}

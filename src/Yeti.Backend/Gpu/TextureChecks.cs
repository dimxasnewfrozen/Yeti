namespace Yeti.Backend;

/// <summary>
/// Argument checks and defaults for textures that the devices share, so a bad call fails the same way on each. The checks
/// throw what the <see cref="IGpuDevice"/> member they serve throws.
/// </summary>
internal static class TextureChecks
{
    /// <summary>
    /// The sampling a new texture starts with: raylib's default (nearest, repeat; the nearest mip with mipmaps), depth
    /// clamped.
    /// </summary>
    public static SamplerDesc DefaultSampler(in TextureDesc desc)
    {
        var wrap = desc.Format.IsDepth() ? WrapMode.Clamp : WrapMode.Repeat;
        return new SamplerDesc(Filter.Nearest, Filter.Nearest, desc.MipLevels > 1 ? MipFilter.Nearest : MipFilter.None, wrap, wrap);
    }

    /// <summary>A full mip chain's level count: 1 + floor(log2(max(width, height))), as raylib's <c>GenTextureMipmaps</c> makes.</summary>
    public static int FullMipLevels(int width, int height)
    {
        var levels = 1;
        for (var size = Math.Max(width, height); size > 1; size >>= 1) levels++;
        return levels;
    }

    /// <summary>Reverses the order of an image's rows in place (a window read back bottom row first).</summary>
    public static void FlipRows(byte[] pixels, int rowBytes, int height)
    {
        var row = new byte[rowBytes];
        for (int top = 0, bottom = height - 1; top < bottom; top++, bottom--)
        {
            var a = pixels.AsSpan(top * rowBytes, rowBytes);
            var b = pixels.AsSpan(bottom * rowBytes, rowBytes);
            a.CopyTo(row);
            b.CopyTo(a);
            row.CopyTo(b);
        }
    }

    /// <summary>Checks <see cref="IGpuDevice.CreateTexture"/>'s <paramref name="desc"/> against <paramref name="device"/>'s limits and formats.</summary>
    /// <exception cref="ArgumentException">Its size, slices or usage aren't possible.</exception>
    /// <exception cref="NotSupportedException">The GPU doesn't support its format.</exception>
    public static void Create(IGpuDevice device, in TextureDesc desc)
    {
        var max = device.Caps.MaxTextureSize;
        if (desc.Width <= 0 || desc.Height <= 0) throw new ArgumentException("A texture needs a positive size.", nameof(desc));
        if (desc.Width > max || desc.Height > max)
            throw new ArgumentException($"A {desc.Width}×{desc.Height} texture is larger than {max} pixels on a side.", nameof(desc));
        if (TextureFormats.CompressedDescError(desc) is { } compressedError) throw new ArgumentException($"Texture '{desc.Name}': {compressedError}.", nameof(desc));
        if (!device.SupportsFormat(desc.Format)) throw new NotSupportedException($"Texture '{desc.Name}': this GPU doesn't support {desc.Format} (check SupportsFormat).");
        if (desc.Depth < 1 || desc.Depth > max) throw new ArgumentException($"Texture '{desc.Name}': {desc.Depth} slices.", nameof(desc));
        if (desc.Is3D && ((desc.Usage & TextureUsage.RenderTarget) != 0 || desc.SampleCount > 1 || desc.Format.IsDepth() || desc.Format.IsBlockCompressed()))
            throw new ArgumentException($"Texture '{desc.Name}': a 3D texture is sampled or storage, uncompressed colour, 1 sample.", nameof(desc));
    }

    /// <summary>
    /// Checks an <c>UpdateTexture</c> of <paramref name="region"/> of a texture of <paramref name="desc"/> with
    /// <paramref name="length"/> bytes of pixels, and returns the bytes the region takes (<paramref name="bytesPerTexel"/> is
    /// the native format's; a block-compressed region counts blocks). 0 for an empty region: there is nothing to upload.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The region is outside its mip level.</exception>
    /// <exception cref="ArgumentException">Too few bytes, or a compressed region that isn't whole blocks.</exception>
    public static int Upload(in TextureDesc desc, in TextureRegion region, int length, int bytesPerTexel)
    {
        var blocks = desc.Format.IsBlockCompressed();
        if (blocks && TextureFormats.CompressedRegionError(desc, region) is { } error) throw new ArgumentException($"UpdateTexture '{desc.Name}': {error}.", nameof(region));
        var slices = Math.Max(1, region.Depth);
        var bytes = blocks ? (int)desc.Format.RegionBytes(region.Width, region.Height) : region.Width * region.Height * slices * bytesPerTexel;
        if (region.Width <= 0 || region.Height <= 0) return 0;
        var levelDepth = Math.Max(1, desc.Depth >> region.MipLevel);
        if (region.Z < 0 || region.Z + slices > levelDepth) throw new ArgumentOutOfRangeException(nameof(region), $"Slices {region.Z}..{region.Z + slices} of a {levelDepth}-slice level.");
        if (length < bytes) throw new ArgumentException($"{length} bytes for a {region.Width}×{region.Height} {desc.Format} region ({bytes} needed).", nameof(length));
        var levelWidth = Math.Max(1, desc.Width >> region.MipLevel);
        var levelHeight = Math.Max(1, desc.Height >> region.MipLevel);
        if (region.X < 0 || region.Y < 0 || region.X + region.Width > levelWidth || region.Y + region.Height > levelHeight)
            throw new ArgumentOutOfRangeException(nameof(region), $"{region} is outside the {levelWidth}×{levelHeight} level.");
        return bytes;
    }

    /// <summary>
    /// Checks a <c>CopyTexture</c> between textures of <paramref name="source"/> and <paramref name="destination"/>;
    /// <paramref name="sameFormat"/>: whether their native formats match.
    /// </summary>
    /// <exception cref="ArgumentException">The textures can't be copied into each other.</exception>
    public static void Copy(in TextureDesc source, in TextureDesc destination, bool sameFormat)
    {
        if (source.Is3D || destination.Is3D) throw new ArgumentException("CopyTexture with a 3D texture: not supported.");
        if (source.Format.IsBlockCompressed() || destination.Format.IsBlockCompressed())
            throw new ArgumentException("CopyTexture with a block-compressed texture: compressed textures are sampled only (as on GL).");
        if (!sameFormat) throw new ArgumentException($"CopyTexture between {source.Format} and {destination.Format}: the formats must match.");
        if (source.SampleCount != destination.SampleCount)
            throw new ArgumentException($"CopyTexture from a {source.SampleCount}-sample to a {destination.SampleCount}-sample texture: copies can't resolve "
                + "multisampling; resolve in the render pass instead (ColorAttachment with StoreOp.Resolve and a resolve texture).");
    }
}

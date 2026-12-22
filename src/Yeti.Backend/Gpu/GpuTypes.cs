namespace Yeti.Backend;

/// <summary>What a buffer is bound as.</summary>
[Flags]
internal enum BufferUsage
{
    /// <summary>No usage (invalid).</summary>
    None = 0,

    /// <summary>Vertex streams, per vertex or per instance.</summary>
    Vertex = 1,

    /// <summary>Indices (<see cref="IndexFormat"/>).</summary>
    Index = 2,

    /// <summary>Uniform data.</summary>
    Uniform = 4,

    /// <summary>
    /// A storage buffer (M22, D-076): read in any stage (<see cref="ICommandList.BindStorage"/>), written in compute
    /// passes (<see cref="ICommandList.BeginComputePass"/>). Needs <see cref="GpuCaps.StorageBuffers"/>. Storage buffers
    /// bind whole (SDL_gpu has no offsets for them), so transient slices can't be storage.
    /// </summary>
    Storage = 8,

    /// <summary>
    /// Arguments of indirect draws and dispatches (<see cref="ICommandList.DrawIndirect"/>,
    /// <see cref="ICommandList.DispatchIndirect"/>; layouts in <see cref="IndirectArgs"/>). Needs
    /// <see cref="GpuCaps.IndirectDraws"/>. SDL_gpu orders a buffer's writes (compute, uploads) before one kind of
    /// later read, its first usage of Vertex, Index, Indirect, then Storage: give a buffer one consuming use in graphics
    /// (arguments in their own buffer, not inside a storage buffer that a shader also reads).
    /// </summary>
    Indirect = 16,
}

/// <summary>
/// The byte layouts of indirect arguments (M22, D-076), tightly packed 32-bit values, as SDL_gpu and Vulkan read them.
/// <c>firstInstance</c> must be 0: per-instance streams are offset on the CPU instead (as for direct draws), and
/// Vulkan needs a feature for anything else.
/// </summary>
internal static class IndirectArgs
{
    /// <summary><see cref="ICommandList.DrawIndirect"/>: vertexCount, instanceCount, firstVertex, firstInstance (16 bytes per draw).</summary>
    public const int DrawBytes = 16;

    /// <summary><see cref="ICommandList.DrawIndexedIndirect"/>: indexCount, instanceCount, firstIndex, vertexOffset (signed), firstInstance (20 bytes per draw).</summary>
    public const int DrawIndexedBytes = 20;

    /// <summary><see cref="ICommandList.DispatchIndirect"/>: groupCountX, groupCountY, groupCountZ (12 bytes).</summary>
    public const int DispatchBytes = 12;
}

/// <summary>A buffer to create.</summary>
/// <param name="Size">Bytes.</param>
/// <param name="Usage">What it is bound as.</param>
/// <param name="Dynamic">Updated every frame or so (GL: <c>GL_DYNAMIC_DRAW</c>); otherwise written once.</param>
/// <param name="Name">A debug label.</param>
internal readonly record struct BufferDesc(int Size, BufferUsage Usage, bool Dynamic = false, string? Name = null);

/// <summary>Index element size.</summary>
internal enum IndexFormat
{
    /// <summary>16-bit indices (raylib's meshes).</summary>
    UInt16,

    /// <summary>32-bit indices.</summary>
    UInt32,
}

/// <summary>Texture pixel formats.</summary>
internal enum TextureFormat
{
    /// <summary>No format (an unused attachment).</summary>
    None,

    /// <summary>8-bit RGBA, unsigned normalized (the swapchain format).</summary>
    Rgba8,

    /// <summary>16-bit float RGBA (HDR targets).</summary>
    Rgba16F,

    /// <summary>32-bit float RGBA (the bone texture).</summary>
    Rgba32F,

    /// <summary>16-bit float red-green (M22 S4: the motion-vector target).</summary>
    Rg16F,

    /// <summary>32-bit float, one channel.</summary>
    R32F,

    /// <summary>8-bit, one channel, unsigned normalized.</summary>
    R8,

    /// <summary>24-bit depth.</summary>
    Depth24,

    /// <summary>32-bit float depth.</summary>
    Depth32F,

    /// <summary>
    /// BC1 (DXT1) RGBA, unsigned normalized: 8 bytes per 4×4 block, 1-bit alpha. GL needs
    /// <c>EXT_texture_compression_s3tc</c>; check <see cref="IGpuDevice.SupportsFormat"/>.
    /// </summary>
    Bc1,

    /// <summary>BC4 (RGTC1) red, unsigned normalized: 8 bytes per 4×4 block (masks, height, roughness). GL 3.0 core.</summary>
    Bc4,

    /// <summary>BC5 (RGTC2) red-green, unsigned normalized: 16 bytes per 4×4 block (normal maps). GL 3.0 core.</summary>
    Bc5,

    /// <summary>
    /// BC7 (BPTC) RGBA, unsigned normalized: 16 bytes per 4×4 block (colour and alpha). GL needs
    /// <c>ARB_texture_compression_bptc</c> (core from 4.2); check <see cref="IGpuDevice.SupportsFormat"/>.
    /// </summary>
    Bc7,

    /// <summary>
    /// 8-bit, one channel, unsigned integer (M23b B4): the variable-rate shading image (<see cref="TextureUsage.ShadingRate"/>),
    /// written by compute as storage and read by the rasterizer. The native device only.
    /// </summary>
    R8Uint,
}

/// <summary>Helpers for <see cref="TextureFormat"/>.</summary>
internal static class TextureFormats
{
    /// <summary>Bytes per pixel as uploaded and read back (Depth24 is read as 32-bit).</summary>
    public static int BytesPerPixel(this TextureFormat format) => format switch
    {
        TextureFormat.Rgba8 => 4,
        TextureFormat.Rgba16F => 8,
        TextureFormat.Rgba32F => 16,
        TextureFormat.Rg16F => 4,
        TextureFormat.R32F => 4,
        TextureFormat.R8 => 1,
        TextureFormat.R8Uint => 1,
        TextureFormat.Depth24 => 4,
        TextureFormat.Depth32F => 4,
        _ => 0,
    };

    /// <summary>Whether the format is a depth format.</summary>
    public static bool IsDepth(this TextureFormat format) => format is TextureFormat.Depth24 or TextureFormat.Depth32F;

    /// <summary>
    /// Whether the format is block-compressed (BC1/BC4/BC5/BC7, M21 CT1; docs/design/shipping-essentials.md 3.2). Such
    /// textures are sampled only: no render target, multisampling, <see cref="ICommandList.GenerateMipmaps"/> (mips come
    /// from the file), <see cref="ICommandList.CopyTexture"/> or <see cref="ICommandList.Readback"/>; uploads cover whole
    /// 4×4 blocks (<see cref="CompressedRegionError"/>).
    /// </summary>
    public static bool IsBlockCompressed(this TextureFormat format) => format is TextureFormat.Bc1 or TextureFormat.Bc4 or TextureFormat.Bc5 or TextureFormat.Bc7;

    /// <summary>Bytes per 4×4 block of a block-compressed format (8 for BC1/BC4, 16 for BC5/BC7); 0 otherwise.</summary>
    public static int BlockBytes(this TextureFormat format) => format switch
    {
        TextureFormat.Bc1 or TextureFormat.Bc4 => 8,
        TextureFormat.Bc5 or TextureFormat.Bc7 => 16,
        _ => 0,
    };

    /// <summary>
    /// The bytes a <paramref name="width"/>×<paramref name="height"/> region holds as uploaded: whole 4×4 blocks for a
    /// block-compressed format (rows are block rows, top-down), tightly packed pixels otherwise.
    /// </summary>
    public static long RegionBytes(this TextureFormat format, int width, int height) => format.IsBlockCompressed()
        ? (long)((width + 3) / 4) * ((height + 3) / 4) * format.BlockBytes()
        : (long)width * height * format.BytesPerPixel();

    /// <summary>The size of mip <paramref name="level"/> of a <paramref name="width"/>×<paramref name="height"/> texture (each side at least 1).</summary>
    public static (int Width, int Height) LevelSize(int width, int height, int level) => (Math.Max(1, width >> level), Math.Max(1, height >> level));

    /// <summary>
    /// Why an upload of <paramref name="region"/> into a block-compressed texture is illegal, or null when it is legal:
    /// the region must lie inside its mip level and start on a 4×4 block, and its width and height must be multiples of
    /// 4 or reach the level's edge. Null for formats that aren't block-compressed.
    /// </summary>
    public static string? CompressedRegionError(in TextureDesc desc, in TextureRegion region)
    {
        if (!desc.Format.IsBlockCompressed()) return null;
        if (region.MipLevel < 0 || region.MipLevel >= Math.Max(1, desc.MipLevels)) return $"mip {region.MipLevel} is not one of the texture's {desc.MipLevels} levels";
        var (w, h) = LevelSize(desc.Width, desc.Height, region.MipLevel);
        if (region.X < 0 || region.Y < 0 || region.Width <= 0 || region.Height <= 0 || region.X + region.Width > w || region.Y + region.Height > h)
            return $"{region} is outside the {w}×{h} level";
        if (region.X % 4 != 0 || region.Y % 4 != 0) return $"{region} doesn't start on a 4×4 block";
        if ((region.Width % 4 != 0 && region.X + region.Width != w) || (region.Height % 4 != 0 && region.Y + region.Height != h))
            return $"{region} isn't whole 4×4 blocks (a side that isn't a multiple of 4 must reach the level's edge)";
        return null;
    }

    /// <summary>
    /// Why a texture of <paramref name="desc"/> can't be created, or null: a block-compressed texture is sampled only
    /// (no render target, no multisampling).
    /// </summary>
    public static string? CompressedDescError(in TextureDesc desc) =>
        !desc.Format.IsBlockCompressed() ? null
        : (desc.Usage & TextureUsage.RenderTarget) != 0 ? $"a {desc.Format} texture can't be a render target"
        : desc.SampleCount > 1 ? $"a {desc.Format} texture can't be multisampled"
        : null;
}

/// <summary>How a texture is used.</summary>
[Flags]
internal enum TextureUsage
{
    /// <summary>No usage (invalid).</summary>
    None = 0,

    /// <summary>Read by shaders.</summary>
    Sampled = 1,

    /// <summary>A render pass attachment (colour or depth).</summary>
    RenderTarget = 2,

    /// <summary>
    /// A storage texture (M22, D-076): written in compute passes, read with <c>imageLoad</c> in compute. Graphics stages
    /// read it with <c>imageLoad</c> only without <see cref="Sampled"/> (SDL_gpu forbids both on one texture); with it,
    /// they sample it. Needs <see cref="GpuCaps.Compute"/> and a format the GPU can store (RGBA8, RGBA16F, RGBA32F, R32F
    /// everywhere).
    /// </summary>
    Storage = 4,

    /// <summary>
    /// A shading-rate attachment (M23b B4, <see cref="GpuFeatures2.VariableRateShading"/>): an <see cref="TextureFormat.R8Uint"/>
    /// texture with one texel per <see cref="GpuCaps2.ShadingRateTexelSize"/>-pixel tile, each holding a <see cref="ShadingRate"/>;
    /// attached to render passes with <see cref="RenderPassDesc.ShadingRate"/>. The native full tier only.
    /// </summary>
    ShadingRate = 8,
}

/// <summary>A 2D texture to create, or a 3D one with <paramref name="Depth"/> above 1.</summary>
/// <param name="Width">Width in pixels.</param>
/// <param name="Height">Height in pixels.</param>
/// <param name="Format">Pixel format.</param>
/// <param name="Usage">Sampled, rendered to, or both.</param>
/// <param name="MipLevels">Mip levels, 1 = no mipmaps (fill them with <see cref="ICommandList.GenerateMipmaps"/>).</param>
/// <param name="SampleCount">Multisample count, 1 = none (render targets only; resolve into a 1-sample texture).</param>
/// <param name="Name">A debug label.</param>
/// <param name="Depth">
/// Slices of a 3D texture (M22, D-076: froxel volumes); 1 = a 2D texture. A 3D texture needs
/// <see cref="GpuCaps.Textures3D"/>, is sampled (<c>sampler3D</c>) or storage, never a render target or multisampled,
/// and is neither read back nor copied.
/// </param>
internal readonly record struct TextureDesc(
    int Width, int Height, TextureFormat Format, TextureUsage Usage = TextureUsage.Sampled, int MipLevels = 1, int SampleCount = 1, string? Name = null,
    int Depth = 1)
{
    /// <summary>Whether it is a 3D texture.</summary>
    public bool Is3D => Depth > 1;
}

/// <summary>Texel filtering.</summary>
internal enum Filter
{
    /// <summary>Nearest texel.</summary>
    Nearest,

    /// <summary>Bilinear.</summary>
    Linear,
}

/// <summary>Mipmap selection.</summary>
internal enum MipFilter
{
    /// <summary>Level 0 only.</summary>
    None,

    /// <summary>Nearest level.</summary>
    Nearest,

    /// <summary>Blend two levels (trilinear with <see cref="Filter.Linear"/>).</summary>
    Linear,
}

/// <summary>Texture coordinate wrapping.</summary>
internal enum WrapMode
{
    /// <summary>Tile.</summary>
    Repeat,

    /// <summary>Clamp to the edge texel.</summary>
    Clamp,

    /// <summary>Tile, mirrored every other time.</summary>
    Mirror,
}

/// <summary>Depth comparison for samplers and depth tests.</summary>
internal enum CompareOp
{
    /// <summary>No comparison (samplers) / always passes (depth test).</summary>
    Always,

    /// <summary>Passes when the new value is less.</summary>
    Less,

    /// <summary>Passes when the new value is less or equal.</summary>
    LessEqual,

    /// <summary>Passes when equal.</summary>
    Equal,

    /// <summary>Passes when greater.</summary>
    Greater,

    /// <summary>Passes when greater or equal.</summary>
    GreaterEqual,

    /// <summary>Never passes.</summary>
    Never,
}

/// <summary>A sampler, cached by value.</summary>
/// <param name="MinFilter">Minification filter.</param>
/// <param name="MagFilter">Magnification filter.</param>
/// <param name="MipFilter">Mip selection.</param>
/// <param name="WrapU">Horizontal wrapping.</param>
/// <param name="WrapV">Vertical wrapping.</param>
/// <param name="Compare">Depth comparison (shadow samplers); <see cref="CompareOp.Always"/> = none.</param>
/// <param name="MaxAnisotropy">
/// The most anisotropic samples (1 = off, up to 16). Honoured where it helps, with linear minification and mipmaps
/// (<see cref="UsesAnisotropy"/>), clamped to what the device supports; a backend without anisotropic filtering
/// ignores it.
/// </param>
/// <param name="MipLodBias">
/// Added to the mip level the hardware picks (negative: sharper, finer levels; M24, for temporal anti-aliasing, whose
/// jitter averages the extra detail). Honoured with mipmaps (<see cref="UsesMipLodBias"/>), clamped to
/// ±<see cref="MaxMipLodBias"/> and to the device's limit; GL ignores it.
/// </param>
/// <param name="MinLod">
/// The finest mip level sampled, after the bias (0: all; M24 A7, texture streaming fades new mips in with it). The native
/// Vulkan backend honours it with mipmaps; SDL3 and GL ignore it, and streaming never sets it there.
/// </param>
internal readonly record struct SamplerDesc(
    Filter MinFilter = Filter.Linear, Filter MagFilter = Filter.Linear, MipFilter MipFilter = MipFilter.None,
    WrapMode WrapU = WrapMode.Repeat, WrapMode WrapV = WrapMode.Repeat, CompareOp Compare = CompareOp.Always, int MaxAnisotropy = 1,
    float MipLodBias = 0f, float MinLod = 0f)
{
    /// <summary>The largest mip bias a sampler asks for, either way: 4 levels.</summary>
    public const float MaxMipLodBias = 4f;

    /// <summary>Whether a backend applies <see cref="MipLodBias"/>: a finite, non-zero bias on a mipmapped lookup with no depth comparison.</summary>
    public bool UsesMipLodBias => MipLodBias != 0f && float.IsFinite(MipLodBias) && MipFilter != MipFilter.None && Compare == CompareOp.Always;

    /// <summary>The mip bias a backend uses: <see cref="MipLodBias"/> clamped to ±<paramref name="deviceMax"/> (and <see cref="MaxMipLodBias"/>), or 0 when <see cref="UsesMipLodBias"/> is false.</summary>
    public float MipLodBiasFor(float deviceMax)
    {
        if (!UsesMipLodBias) return 0f;
        var limit = Math.Min(MaxMipLodBias, Math.Max(0f, deviceMax));
        return Math.Clamp(MipLodBias, -limit, limit);
    }

    /// <summary>The most anisotropic filtering a sampler asks for: 16.</summary>
    public const int MaxAnisotropyLimit = 16;

    /// <summary>
    /// Whether a backend turns anisotropic filtering on for it: <see cref="MaxAnisotropy"/> above 1, linear
    /// minification, mipmaps and no depth comparison.
    /// </summary>
    public bool UsesAnisotropy => MaxAnisotropy > 1 && MinFilter == Filter.Linear && MipFilter != MipFilter.None && Compare == CompareOp.Always;

    /// <summary>The anisotropy a backend uses: <see cref="MaxAnisotropy"/> clamped to 1..<paramref name="deviceMax"/> (and 16), or 1 when <see cref="UsesAnisotropy"/> is false.</summary>
    public float AnisotropyFor(float deviceMax) =>
        UsesAnisotropy ? Math.Clamp(MaxAnisotropy, 1f, Math.Min(MaxAnisotropyLimit, Math.Max(1f, deviceMax))) : 1f;

    /// <summary>Repeat, trilinear: tiling textures with mipmaps (terrain layers).</summary>
    public static SamplerDesc TiledTrilinear => new(Filter.Linear, Filter.Linear, MipFilter.Linear);

    /// <summary>Clamp to edge, bilinear, no mipmaps (sky panoramas and faces, post-processing).</summary>
    public static SamplerDesc ClampedLinear => new(WrapU: WrapMode.Clamp, WrapV: WrapMode.Clamp);
}

/// <summary>
/// A storage buffer or texture bound to a logical storage slot (M22, D-076): read-only by
/// <see cref="ICommandList.BindStorage"/> (render and compute passes), read-write when a compute pass declares it as
/// written (<see cref="ICommandList.BeginComputePass"/>). Buffers and textures number their slots separately, 0..
/// <see cref="StorageSlots.Count"/>-1; a shader names the slot with <c>layout(binding = N)</c>. Exactly one of
/// <paramref name="Buffer"/> and <paramref name="Texture"/> is set.
/// </summary>
/// <param name="Slot">The logical slot.</param>
/// <param name="Buffer">A buffer with <see cref="BufferUsage.Storage"/> (bound whole).</param>
/// <param name="Texture">A texture with <see cref="TextureUsage.Storage"/>.</param>
/// <param name="MipLevel">The texture's mip level a compute pass writes.</param>
internal readonly record struct StorageBinding(int Slot, GpuBuffer Buffer = default, GpuTexture Texture = default, int MipLevel = 0)
{
    /// <summary>Whether it binds a texture (else a buffer).</summary>
    public bool IsTexture => !Texture.IsNull;

    /// <summary>A storage buffer at <paramref name="slot"/>.</summary>
    public static StorageBinding Of(int slot, GpuBuffer buffer) => new(slot, buffer);

    /// <summary>A storage texture (mip <paramref name="mipLevel"/>) at <paramref name="slot"/>.</summary>
    public static StorageBinding Of(int slot, GpuTexture texture, int mipLevel = 0) => new(slot, Texture: texture, MipLevel: mipLevel);
}

/// <summary>The logical storage slots (M22): buffers and textures each have <see cref="Count"/>.</summary>
internal static class StorageSlots
{
    /// <summary>Slots per kind (buffers, textures): 0..15. SDL3 lets one stage use at most <see cref="PerStage"/> of each.</summary>
    public const int Count = 16;

    /// <summary>The most storage buffers, and the most storage textures, one stage may read (or a compute pass write): SDL_gpu's 8.</summary>
    public const int PerStage = 8;
}

/// <summary>A texture bound to a logical unit for the next draws.</summary>
/// <param name="Unit">Logical unit 0..15 (the documented unit numbers, <see cref="TextureUnits"/>).</param>
/// <param name="Texture">The texture.</param>
/// <param name="Sampler">A sampler, or default for the texture's own filtering and wrapping.</param>
internal readonly record struct TextureBinding(int Unit, GpuTexture Texture, GpuSampler Sampler = default);

/// <summary>
/// An integer rectangle in a target's pixels. Viewports, scissors and clear rectangles use OpenGL window coordinates
/// (origin at the bottom-left of the framebuffer, which for an off-screen target is its first row in memory), because
/// C# keeps GL conventions (D-073); a backend with a top-left origin converts.
/// </summary>
/// <param name="X">Left.</param>
/// <param name="Y">Bottom (GL window coordinates).</param>
/// <param name="Width">Width.</param>
/// <param name="Height">Height.</param>
internal readonly record struct RectI(int X, int Y, int Width, int Height)
{
    /// <summary>Whether the rectangles share at least one pixel.</summary>
    public bool Overlaps(in RectI other) =>
        X < other.X + other.Width && other.X < X + Width && Y < other.Y + other.Height && other.Y < Y + Height;
}

/// <summary>A region of one mip level of a texture.</summary>
/// <param name="X">Left texel.</param>
/// <param name="Y">First row, as stored (row 0 is the first row of the uploaded pixels).</param>
/// <param name="Width">Width in texels.</param>
/// <param name="Height">Height in texels.</param>
/// <param name="MipLevel">The mip level.</param>
/// <param name="Z">First slice of a 3D texture (0 for 2D).</param>
/// <param name="Depth">Slices of a 3D texture (1 for 2D); the data is slice after slice, each slice rows top-down.</param>
internal readonly record struct TextureRegion(int X, int Y, int Width, int Height, int MipLevel = 0, int Z = 0, int Depth = 1);

/// <summary>A texture-to-texture copy (colour or depth; same format and size, both 1-sample unless resolving).</summary>
/// <param name="Source">Copied from.</param>
/// <param name="Destination">Copied to.</param>
/// <param name="Region">The region, the same in both.</param>
internal readonly record struct TextureCopy(GpuTexture Source, GpuTexture Destination, RectI Region);

/// <summary>Pixels read back from the GPU or handed to it: rows top-down (row 0 is the image's top).</summary>
/// <param name="Width">Width.</param>
/// <param name="Height">Height.</param>
/// <param name="Format">Pixel format.</param>
/// <param name="Pixels">Tightly packed rows.</param>
internal sealed record ImageData(int Width, int Height, TextureFormat Format, byte[] Pixels)
{
    /// <summary>The RGBA8 pixel at (<paramref name="x"/>, <paramref name="y"/>), y from the top.</summary>
    public Color GetRgba8(int x, int y)
    {
        var i = (y * Width + x) * 4;
        return new Color(Pixels[i], Pixels[i + 1], Pixels[i + 2], Pixels[i + 3]);
    }
}

/// <summary>What the device can do.</summary>
/// <param name="MaxTextureSize">The largest texture side.</param>
/// <param name="MaxMsaa">The largest render-target sample count.</param>
/// <param name="TimestampQueries">Whether <see cref="ICommandList.Timestamp"/> measures anything.</param>
/// <param name="SamplerObjects">Whether samplers are separate objects (GL 3.3); otherwise the texture's parameters are set.</param>
/// <param name="FramesInFlight">How many frames the GPU may lag; destroyed objects are freed after this many frames.</param>
/// <param name="DebugGroups">Whether debug groups reach a capture tool (GL: KHR_debug).</param>
/// <param name="Compute">
/// Compute shaders and passes (<see cref="IGpuDevice.CreateComputeShader"/>, <see cref="ICommandList.BeginComputePass"/>)
/// and storage textures (M22, D-076). SDL3: true; GL 3.3: false (the calls throw <see cref="NotSupportedException"/>).
/// </param>
/// <param name="StorageBuffers">Storage buffers (<see cref="BufferUsage.Storage"/>, <see cref="ICommandList.BindStorage"/>). SDL3: true; GL 3.3: false.</param>
/// <param name="IndirectDraws">Indirect draws and dispatches (<see cref="BufferUsage.Indirect"/>). SDL3: true; GL 3.3: false.</param>
/// <param name="Textures3D">3D textures (<see cref="TextureDesc.Depth"/>). SDL3: true; GL 3.3 (here): false.</param>
/// <param name="StorageTextures3D">
/// M22 S8: RGBA16F 3D textures that compute passes write and graphics stages read as storage (<c>imageLoad</c>), and
/// sampled ones compute passes write: what volumetric fog's froxel volumes need. SDL3 asks
/// <c>SDL_GPUTextureSupportsFormat</c> (true on Vulkan; Metal lacks 3D storage writes on some older GPUs); GL 3.3: false.
/// </param>
/// <param name="TimestampsPerFrame">
/// How many <see cref="ICommandList.Timestamp"/> marks one frame holds; later ones are dropped. GL: 64. 0 (the default)
/// with <see cref="TimestampQueries"/> is <see cref="DeviceOptions.DefaultTimestampsPerFrame"/>.
/// </param>
internal readonly record struct GpuCaps(
    int MaxTextureSize, int MaxMsaa, bool TimestampQueries, bool SamplerObjects, int FramesInFlight, bool DebugGroups,
    bool Compute = false, bool StorageBuffers = false, bool IndirectDraws = false, bool Textures3D = false, bool StorageTextures3D = false,
    int TimestampsPerFrame = 0)
{
    /// <summary>The timestamp marks a frame holds: 0 without <see cref="TimestampQueries"/>, else <see cref="TimestampsPerFrame"/> or the default.</summary>
    public int TimestampCapacity => !TimestampQueries ? 0 : TimestampsPerFrame > 0 ? TimestampsPerFrame : DeviceOptions.DefaultTimestampsPerFrame;
}

/// <summary>
/// The backend's coordinate conventions (docs/design/backend-abstraction.md 2.5). C# always works in OpenGL clip
/// space; these say what the backend does differently, so shaders and passes can compensate.
/// </summary>
/// <remarks>
/// SDL3 keeps GL's framebuffer layout (D-074 addendum, docs/design/sdl3-backend.md 2.1): its vertex wrapper negates clip
/// Y, its pipelines invert the front face and the window is presented with a flipped blit, so memory rows,
/// <c>gl_FragCoord</c>, viewports and depth values match GL and <c>yeti_platform.glsl</c> is GL's text.
/// </remarks>
/// <param name="OffscreenFlipY">Off-screen passes flip Y so row 0 is the image's top (GL and SDL3: true).</param>
/// <param name="ClipDepthZeroToOne">Clip-space depth is 0..1 (SDL3) instead of -1..1 (GL); the vertex wrapper maps GL's range onto it.</param>
/// <param name="FragCoordOriginTopLeft"><c>gl_FragCoord</c>'s origin is the top-left instead of the bottom-left (GL and SDL3: false).</param>
/// <param name="FlipClipY">The vertex wrapper negates <c>gl_Position.y</c> (SDL3: true), so NDC -1 lands on memory row 0 as on GL.</param>
/// <param name="WindowFlipY">
/// M23 A6b (D-077): the window is drawn like an off-screen target (Y flipped, rectangles from its top row), so the back
/// buffer is top-row-first and is presented without a flip (the native Vulkan backend). GL and SDL3: false, the window
/// keeps GL's layout.
/// </param>
/// <param name="ReverseZ">
/// M23 A6b (D-077): depth targets hold reverse-Z (near 1, far 0) although v1 programs and C# keep writing standard depth
/// tests and clear values: the device inverts the depth range, flips the compares and converts depth clear values and
/// readbacks. Shaders that read a depth texture decode it with <c>yetiDepth</c> (<c>yeti_platform.glsl</c>, which also
/// defines <c>YETI_V2_TARGET</c>). The native Vulkan backend: true.
/// </param>
internal readonly record struct GpuConventions(
    bool OffscreenFlipY, bool ClipDepthZeroToOne, bool FragCoordOriginTopLeft, bool FlipClipY = false, bool WindowFlipY = false, bool ReverseZ = false)
{
    /// <summary>OpenGL's conventions.</summary>
    public static GpuConventions OpenGl => new(true, false, false);

    /// <summary>The SDL3 GPU backend's conventions: GL's layout, with 0..1 clip depth and clip Y negated in the vertex wrapper.</summary>
    public static GpuConventions Sdl3 => new(true, true, false, FlipClipY: true);

    /// <summary>
    /// The native Vulkan backend's v1 conventions on the full tier (M23 A6b, D-077 A6 answers): SDL3's toolchain and
    /// off-screen layout, with the window drawn like an off-screen target (every camera image is top-row-first, the window
    /// presented without a flip) and reverse-Z depth.
    /// </summary>
    public static GpuConventions Native => new(true, true, false, FlipClipY: true, WindowFlipY: true, ReverseZ: true);

    /// <summary>
    /// Whether every image a camera draws (off-screen targets and the window) has its top row first in memory: with
    /// <see cref="WindowFlipY"/>, or without an off-screen flip. GL and SDL3: false (the window keeps GL's layout). Atlases
    /// (shadow, IBL, impostor tiles) are drawn unflipped on every backend and read through <c>yetiNdcToUv</c>.
    /// </summary>
    public bool TopRowFirst => WindowFlipY || !OffscreenFlipY;

    /// <summary>A v1 depth value (standard: near 0, far 1) as a depth target holds it: 1 − <paramref name="depth"/> with <see cref="ReverseZ"/>.</summary>
    public float StoredDepth(float depth) => ReverseZ ? 1f - depth : depth;
}

/// <summary>How the device is created.</summary>
/// <param name="Debug">Validate more (GL: check <c>glGetError</c> at transitions; SDL3: Vulkan's validation layers when installed) and label objects.</param>
/// <param name="TransientRingBytes">The transient ring's starting size per frame; it grows when a frame needs more.</param>
/// <param name="AppName">The app's name, for per-user storage such as the default shader cache (null: "Yeti").</param>
/// <param name="ShaderCacheDirectory">
/// SDL3: where compiled shaders are cached between runs. Null (the default) is the per-user
/// <c>&lt;local app data&gt;/Yeti/&lt;AppName&gt;/shader-cache</c>; an empty string turns the disk cache off (the embedded
/// seed of the engine's programs still applies). GL ignores it.
/// </param>
/// <param name="LoadBatchBytes">
/// SDL3: load-time uploads are batched into one command buffer, submitted at the next frame or once this many bytes
/// are staged (default 64 MB). GL ignores it.
/// </param>
/// <param name="TimestampsPerFrame">
/// The native Vulkan device: GPU timestamp queries one frame may record (the render graph uses two per pass, the
/// profiler two per timed section); more are dropped with one warning. 0 (the default) is
/// <see cref="DefaultTimestampsPerFrame"/>. Other devices ignore it.
/// </param>
/// <param name="HeapTextures">
/// The native Vulkan device (M23 A5): texture slots in the bindless heap (sampled and storage images share them); 0 is
/// the default (16,384), clamped to the GPU's limits. Other devices ignore it.
/// </param>
/// <param name="HeapBuffers">The native device: storage buffer slots in the heap; 0 is the default (4,096).</param>
/// <param name="HeapSamplers">The native device: sampler slots in the heap; 0 is the default (256).</param>
internal readonly record struct DeviceOptions(
    bool Debug = false, int TransientRingBytes = 4 << 20, string? AppName = null, string? ShaderCacheDirectory = null, int LoadBatchBytes = 64 << 20,
    int TimestampsPerFrame = 0, int HeapTextures = 0, int HeapBuffers = 0, int HeapSamplers = 0)
{
    /// <summary>The timestamp queries a frame may record when <see cref="TimestampsPerFrame"/> is 0: 512 (256 timed passes).</summary>
    public const int DefaultTimestampsPerFrame = 512;

    /// <summary><see cref="TimestampsPerFrame"/>, or the default when it is 0 or less.</summary>
    public int TimestampCapacity => TimestampsPerFrame > 0 ? TimestampsPerFrame : DefaultTimestampsPerFrame;
}

/// <summary>One GPU timestamp from a completed frame.</summary>
/// <param name="Frame">The device frame it was recorded in.</param>
/// <param name="Query">The id the caller passed to <see cref="ICommandList.Timestamp"/>.</param>
/// <param name="Nanoseconds">GPU time in nanoseconds (only differences between timestamps of one frame mean anything).</param>
internal readonly record struct GpuTimestamp(long Frame, int Query, ulong Nanoseconds);

/// <summary>A shader's sources.</summary>
/// <param name="VertexSource">GLSL 330 vertex stage.</param>
/// <param name="FragmentSource">GLSL 330 fragment stage.</param>
/// <param name="Name">A debug label for logs.</param>
internal readonly record struct ShaderDesc(string VertexSource, string FragmentSource, string? Name = null);

/// <summary>
/// A compute shader's source (M22, D-076): GLSL <c>#version 450</c>, after <see cref="ShaderPreprocessor.PrepareCompute"/>.
/// The workgroup size comes from its <c>layout(local_size_x = ...) in;</c>. Loose uniforms form its uniform block
/// (<see cref="ICommandList.PushUniforms"/>), samplers read logical units (<see cref="ICommandList.BindTextures"/>), and
/// storage buffers and images name their logical slot with <c>layout(binding = N)</c>: <c>readonly</c> ones are bound
/// with <see cref="ICommandList.BindStorage"/>, the others must be declared written by the compute pass.
/// </summary>
/// <param name="Source">The GLSL source.</param>
/// <param name="Name">A debug label for logs.</param>
internal readonly record struct ComputeShaderDesc(string Source, string? Name = null);

/// <summary>The result of <see cref="IGpuDevice.CreateShader"/>.</summary>
/// <param name="Shader">The program; default when it failed.</param>
/// <param name="Reflection">Its uniforms, textures and inputs; null when it failed.</param>
/// <param name="Log">The compile or link log; empty on success unless the driver warned.</param>
internal readonly record struct ShaderResult(GpuShader Shader, ShaderReflection? Reflection, string Log)
{
    /// <summary>Whether the program compiled and linked.</summary>
    public bool Ok => !Shader.IsNull;
}

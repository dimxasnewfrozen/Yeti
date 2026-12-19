using System.Runtime.CompilerServices;
using Raylib_cs;
using Yeti.Backend;
using Yeti.Backend.Raylib;
using RlMesh = Raylib_cs.Mesh;
using RlRenderTexture = Raylib_cs.RenderTexture2D;
using RlTexture = Raylib_cs.Texture2D;

namespace Yeti.Graphics;

/// <summary>
/// The client's GPU resources on the device (M19 S4, D-073): textures, render targets, shadow and decal depth buffers,
/// mesh, instance and bone buffers are created, uploaded and destroyed through <see cref="IGpuDevice"/>. Lit mesh draws
/// go through the device since S7a (<see cref="MeshDraw"/>); the rest still draws through raylib (S6–S8 port it). Main
/// thread only.
/// </summary>
/// <remarks>
/// <para><b>Transitional (removed in S11).</b> Unported raylib code needs raylib's structs, so this class hands out
/// <see cref="RlTexture"/>, <see cref="RlRenderTexture"/> and <see cref="RlMesh"/> values that point at the device's
/// objects through <see cref="GlDevice.GlId(GpuTexture)"/>, <see cref="GlDevice.GlFramebuffer"/> and raylib VAOs over
/// device buffers, and remembers which device handles stand behind them (by GL framebuffer and VAO id) so the raylib
/// structs can be freed. The device is process-wide here because raylib's context is: the runner attaches it when the
/// window opens on a GPU backend and detaches it when it closes.</para>
/// <para><b>Uploads.</b> At load time (between frames) data goes up through the device's <c>Upload*</c> calls; during a
/// frame (a render system creating a texture, a per-frame bone or instance upload) through the frame's command list,
/// before any pass reads it (D-073). <see cref="Upload(GpuTexture, in TextureRegion, ReadOnlySpan{byte})"/> and its
/// overloads pick the path.</para>
/// </remarks>
internal static unsafe class GpuInterop
{
    /// <summary>raylib's vertex buffer slots (<c>vboId[]</c>): position, texcoord, normal, colour, tangent, texcoord2, indices.</summary>
    public const int MeshSlots = 7, IndexSlot = 6;

    private const uint VboIdCapacity = 16;

    private static IGpuDevice? _device;
    private static readonly Dictionary<uint, (GpuTexture Color, GpuTexture Depth)> TargetsByFramebuffer = [];
    private static readonly Dictionary<uint, MeshGpu> MeshesByVao = [];
    private static readonly Dictionary<uint, GpuTexture> TexturesByGl = [];
    private static GpuTexture _defaultFont;

    /// <summary>Whether a device is attached (a window is open on a GPU backend).</summary>
    public static bool HasDevice => _device != null;

    /// <summary>The attached device.</summary>
    /// <exception cref="InvalidOperationException">No device: the window isn't open, or the backend has no GPU.</exception>
    public static IGpuDevice Device => _device ?? throw new InvalidOperationException(
        "GPU resources need the window and its GPU device: create them in app.OnStartup or in a system, not while building the app.");

    /// <summary>The attached GL device, for the transitional GL-id adapters; null on other devices.</summary>
    public static GlDevice? Gl => _device as GlDevice;

    /// <summary>Attaches the window's device (the runner, once the window is open).</summary>
    internal static void Attach(IGpuDevice device)
    {
        _device = device;
        TargetsByFramebuffer.Clear();
        MeshesByVao.Clear();
        TexturesByGl.Clear();
        _defaultFont = default;
    }

    /// <summary>Detaches <paramref name="device"/> if it is the attached one (the runner, before disposing it).</summary>
    internal static void Detach(IGpuDevice device)
    {
        if (!ReferenceEquals(_device, device)) return;
        _device = null;
        TargetsByFramebuffer.Clear();
        MeshesByVao.Clear();
        TexturesByGl.Clear();
        _defaultFont = default;
    }

    // ---------------------------------------------------------------- 2D (S6)

    /// <summary>
    /// The render pass 2D drawing goes into (transitional, until S8 makes passes explicit): the framebuffer raylib has
    /// bound (<see cref="GlDevice.RaylibFramebuffer"/>), as a pass that keeps its contents: the window, or a target made
    /// by <see cref="CreateRenderTexture"/>. The window on devices other than GL.
    /// </summary>
    /// <exception cref="InvalidOperationException">raylib has a framebuffer bound that the device didn't make.</exception>
    /// <summary>
    /// The pass for 2D drawing on <paramref name="surface"/> as raylib has it bound (S7a): the window, or the off-screen
    /// target <see cref="RenderSurface.Begin"/> bound, found without asking GL. <paramref name="framebuffer"/> is the GL
    /// framebuffer; false (and <see cref="RaylibTargetPass"/>, which asks GL) when the bound target isn't known.
    /// </summary>
    public static bool SurfacePass(in RenderSurface surface, out RenderPassDesc pass, out uint framebuffer)
    {
        framebuffer = 0;
        if (!surface.Offscreen || Gl == null)
        {
            pass = RenderPassDesc.Swapchain();
            return Gl != null;
        }
        var bound = RenderSurface.Bound;
        if (bound.Id != 0 && TargetsByFramebuffer.TryGetValue(bound.Id, out var target))
        {
            framebuffer = bound.Id;
            pass = new RenderPassDesc(target.Color.IsNull ? 0 : 1, new ColorAttachment(target.Color), new DepthAttachment(target.Depth), Name: "2d target");
            return true;
        }
        pass = RaylibTargetPass();
        return false;
    }

    public static RenderPassDesc RaylibTargetPass()
    {
        if (Gl is not { } gl) return RenderPassDesc.Swapchain();
        var fbo = gl.RaylibFramebuffer();
        if (fbo == 0) return RenderPassDesc.Swapchain();
        if (!TargetsByFramebuffer.TryGetValue(fbo, out var target))
            throw new InvalidOperationException($"2D drawing into framebuffer {fbo}, which the device didn't make.");
        return new RenderPassDesc(target.Color.IsNull ? 0 : 1, new ColorAttachment(target.Color), new DepthAttachment(target.Depth), Name: "2d target");
    }

    /// <summary>
    /// raylib's default font texture on the device (adopted, not owned: raylib frees it when the window closes); null
    /// without the GL device. Transitional: the default font becomes Yeti's own in S11.
    /// </summary>
    public static GpuTexture RaylibDefaultFontTexture()
    {
        if (Gl is not { } gl) return default;
        if (!_defaultFont.IsNull) return _defaultFont;
        var texture = Raylib.GetFontDefault().Texture;
        if (texture.Id == 0) return default;
        _defaultFont = gl.AdoptTexture(texture.Id, new TextureDesc(texture.Width, texture.Height, TextureFormat.Rgba8, Name: "raylib default font"), owned: false);
        return _defaultFont;
    }

    /// <summary>
    /// What raylib's shapes sample on <paramref name="device"/>: on the window's GL device, raylib's shapes texture (the
    /// default font's white glyph, set by <c>InitWindow</c>; its rectangle depends on MSAA); elsewhere the white texture.
    /// </summary>
    public static ShapesTexture RaylibShapesTexture(IGpuDevice device)
    {
        if (device is not GlDevice gl || !ReferenceEquals(gl, _device)) return new ShapesTexture(device.White, 1, 1, new Rect(0, 0, 1, 1));
        var texture = Raylib.GetShapesTexture();
        var rect = Raylib.GetShapesTextureRectangle();
        GpuTexture handle;
        if (texture.Id == Raylib.GetFontDefault().Texture.Id) handle = RaylibDefaultFontTexture();
        else if (texture.Id == Rlgl.GetTextureIdDefault()) handle = device.White;
        else handle = gl.AdoptTexture(texture.Id, new TextureDesc(texture.Width, texture.Height, TextureFormat.Rgba8, Name: "raylib shapes"), owned: false);
        return new ShapesTexture(handle, texture.Width, texture.Height, new Rect(rect.X, rect.Y, rect.Width, rect.Height));
    }

    // ---------------------------------------------------------------- uploads

    /// <summary>Writes texels: through the frame's command list during a frame, as a load-time upload otherwise.</summary>
    public static void Upload(GpuTexture texture, in TextureRegion region, ReadOnlySpan<byte> pixels)
    {
        var device = Device;
        if (device.FrameCommands is { } commands) commands.UpdateTexture(texture, region, pixels);
        else device.UploadTexture(texture, region, pixels);
    }

    /// <summary>Writes buffer bytes: through the frame's command list during a frame, as a load-time upload otherwise.</summary>
    public static void Upload(GpuBuffer buffer, int offset, ReadOnlySpan<byte> data)
    {
        var device = Device;
        if (device.FrameCommands is { } commands) commands.UpdateBuffer(buffer, offset, data);
        else device.UploadBuffer(buffer, offset, data);
    }

    /// <summary>Fills a texture's mip levels from level 0, on the frame's command list or at load time.</summary>
    public static void GenerateMipmaps(GpuTexture texture)
    {
        var device = Device;
        if (device.FrameCommands is { } commands) commands.GenerateMipmaps(texture);
        else device.UploadMipmaps(texture);
    }

    /// <summary>Copies a region between textures, on the frame's command list or at load time.</summary>
    public static void Copy(in TextureCopy copy)
    {
        var device = Device;
        if (device.FrameCommands is { } commands) commands.CopyTexture(copy);
        else device.UploadCopy(copy);
    }

    // ---------------------------------------------------------------- uniforms

    /// <summary>
    /// Applies a program's uniforms (M19 S5). On GL while raylib owns the context (it draws next), they are applied at
    /// once (<see cref="GlDevice.ApplyForRaylib"/>, what raylib's <c>SetShaderValue</c> did). While the device holds it
    /// (S7a: during a camera's <see cref="MeshDraw"/> draws) they are pushed, for the device's next draw with the
    /// program, rather than handing the context back for each; a hand-back to raylib applies what is still pending. On
    /// other devices they are pushed on the open frame's command list. No device or no frame: nothing to do.
    /// </summary>
    /// <remarks>
    /// <paramref name="current"/>: the caller made the program current itself (<c>Rlgl.EnableShader</c>) and draws
    /// with raw rlgl next; the GL device then doesn't bind it again (what <c>rlSetUniform</c> did, as opposed to
    /// <c>SetShaderValue</c>), so the GL call stream stays the one raylib issued.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    public static void Push(UniformBlock block, bool current = false)
    {
        if (_device is GlDevice gl)
        {
            if (gl.InRaylib) gl.ApplyForRaylib(block, current);
            else gl.PushUniforms(block);
        }
        else _device?.FrameCommands?.PushUniforms(block);
    }

    /// <summary>
    /// Transitional (S7a, removed in S11): gives the GL context back to raylib before raylib draws, flushing what the
    /// device left pending (<see cref="GlDevice.EnterRaylib"/>). A no-op when raylib has it or on other devices.
    /// </summary>
    public static void EnterRaylib() => Gl?.EnterRaylib();

    /// <summary>
    /// Binds <paramref name="texture"/> to a screen shader's sampler for the 2D draws that follow, through raylib's
    /// batch (<c>SetShaderValueTexture</c>: a free batch unit, the sampler pointed at it, until the batch flushes).
    /// Transitional until <c>Batch2D</c> (S6); the GL device re-points the sampler at its logical unit before it next
    /// draws with the program itself.
    /// </summary>
    public static void BindBatchTexture(GpuProgram program, string sampler, in RlTexture texture)
    {
        if (!program.Ok || texture.Id == 0 || Gl is not { } gl) return;
        var location = program.GlLocation(gl, sampler);
        if (location >= 0) Raylib.SetShaderValueTexture(program.Native, location, texture);
    }

    // ---------------------------------------------------------------- textures

    /// <summary>The mip count raylib's <c>GenTextureMipmaps</c> gives a texture: 1 + floor(log2(max(width, height))).</summary>
    public static int FullMipLevels(int width, int height)
    {
        var levels = 1;
        for (var size = Math.Max(width, height); size > 1; size >>= 1) levels++;
        return levels;
    }

    /// <summary>The sampling raylib's <c>SetTextureFilter</c> sets for <paramref name="filter"/>, keeping <paramref name="current"/>'s wrapping.</summary>
    public static SamplerDesc WithFilter(in SamplerDesc current, TextureFilter filter, int mipLevels)
    {
        var f = filter == TextureFilter.Bilinear ? Filter.Linear : Filter.Nearest;
        return current with { MinFilter = f, MagFilter = f, MipFilter = mipLevels > 1 ? MipFilter.Nearest : MipFilter.None };
    }

    /// <summary>raylib's trilinear filter (<c>TEXTURE_FILTER_TRILINEAR</c>), keeping <paramref name="current"/>'s wrapping.</summary>
    public static SamplerDesc Trilinear(in SamplerDesc current, int mipLevels) => current with
    {
        MinFilter = Filter.Linear,
        MagFilter = Filter.Linear,
        MipFilter = mipLevels > 1 ? MipFilter.Linear : MipFilter.None,
    };

    /// <summary>Creates a sampled texture and uploads <paramref name="pixels"/> (rows top-down) into level 0 when given.</summary>
    public static GpuTexture CreateTexture(int width, int height, TextureFormat format, ReadOnlySpan<byte> pixels, in SamplerDesc sampler,
        int mipLevels = 1, string? name = null)
    {
        var device = Device;
        var texture = Register(device.CreateTexture(new TextureDesc(width, height, format, TextureUsage.Sampled, mipLevels, Name: name)));
        device.SetTextureSampler(texture, sampler);
        if (!pixels.IsEmpty) Upload(texture, new TextureRegion(0, 0, width, height), pixels);
        return texture;
    }

    /// <summary>Sets a texture's filter the way raylib's <c>SetTextureFilter</c> does, keeping its wrapping.</summary>
    public static void SetFilter(GpuTexture texture, TextureFilter filter)
    {
        if (texture.IsNull || _device is not { } device) return;
        device.SetTextureSampler(texture, WithFilter(device.TextureSampler(texture), filter, device.Describe(texture).MipLevels));
    }

    /// <summary>Destroys a texture (deferred to the end of the frame); a null handle or no device is a no-op.</summary>
    public static void Destroy(GpuTexture texture)
    {
        if (texture.IsNull || _device is not { } device) return;
        var id = GlId(texture);
        if (id != 0 && TexturesByGl.TryGetValue(id, out var known) && known == texture) TexturesByGl.Remove(id);
        device.Destroy(texture);
    }

    /// <summary>Remembers a device texture by its GL id, so raylib views of it lead back to it (<see cref="HandleOf"/>).</summary>
    public static GpuTexture Register(GpuTexture texture)
    {
        var id = GlId(texture);
        if (id != 0) TexturesByGl[id] = texture;
        return texture;
    }

    /// <summary>
    /// The device texture behind a raylib view's GL id, for textures made through this class (loaded, created, render
    /// targets, adopted model textures); null for anything else (raylib's own font, for one).
    /// </summary>
    public static GpuTexture HandleOf(uint glId) => glId != 0 && TexturesByGl.TryGetValue(glId, out var texture) ? texture : default;

    /// <summary>
    /// The device texture a raylib material map's GL id stands for: <see cref="HandleOf"/>, or the device's white
    /// texture for raylib's default one (<c>rlGetTextureIdDefault</c>, which materials use for "no texture"); null for
    /// a GL texture the device doesn't know.
    /// </summary>
    public static GpuTexture DeviceTexture(uint glId)
    {
        var handle = HandleOf(glId);
        if (!handle.IsNull || glId == 0 || _device is not { } device) return handle;
        return GlId(device.White) == glId ? device.White : default;
    }

    /// <summary>
    /// Puts a texture raylib loaded itself (a model's material maps) on the device: the device owns it from now on and
    /// deletes it when it is destroyed. Its sampling is recorded as raylib left it. Adopting the same GL id twice
    /// returns the first handle.
    /// </summary>
    public static GpuTexture Adopt(in RlTexture texture)
    {
        if (texture.Id == 0) return default;
        if (TexturesByGl.TryGetValue(texture.Id, out var known)) return known;
        var gl = Gl ?? throw new InvalidOperationException("Adopting raylib textures needs the GL device.");
        var levels = Math.Max(1, texture.Mipmaps);
        // rlLoadTexture: nearest and repeat, or trilinear when the image brought mipmaps.
        var sampler = levels > 1 ? new SamplerDesc(Filter.Linear, Filter.Linear, MipFilter.Linear) : new SamplerDesc(Filter.Nearest, Filter.Nearest);
        var format = texture.Format switch
        {
            PixelFormat.UncompressedR32 => TextureFormat.R32F,
            PixelFormat.UncompressedR32G32B32A32 or PixelFormat.UncompressedR32G32B32 => TextureFormat.Rgba32F,
            PixelFormat.UncompressedR16G16B16A16 or PixelFormat.UncompressedR16G16B16 => TextureFormat.Rgba16F,
            _ => TextureFormat.Rgba8, // what it samples as (grey and RGB through raylib's swizzles)
        };
        var handle = gl.AdoptTexture(texture.Id, new TextureDesc(texture.Width, texture.Height, format, TextureUsage.Sampled, levels, Name: "model"), owned: true, sampler);
        TexturesByGl[texture.Id] = handle;
        return handle;
    }

    /// <summary>Destroys a buffer (deferred to the end of the frame); a null handle or no device is a no-op.</summary>
    public static void Destroy(GpuBuffer buffer)
    {
        if (!buffer.IsNull) _device?.Destroy(buffer);
    }

    /// <summary>
    /// The raylib struct for a device texture, for code that still draws with raylib: the GL id behind the handle, its
    /// size, mip count and format. Empty (id 0) for a null handle.
    /// </summary>
    public static RlTexture AsRaylib(GpuTexture texture)
    {
        if (texture.IsNull || _device is not { } device) return default;
        var desc = device.Describe(texture);
        return new RlTexture
        {
            Id = Gl?.GlId(texture) ?? 0, Width = desc.Width, Height = desc.Height, Mipmaps = desc.MipLevels, Format = RaylibFormat(desc.Format),
        };
    }

    /// <summary>The GL id behind a texture handle (0 for none), for raw rlgl binding that isn't ported yet.</summary>
    public static uint GlId(GpuTexture texture) => texture.IsNull ? 0 : Gl?.GlId(texture) ?? 0;

    /// <summary>The GL id behind a buffer handle (0 for none).</summary>
    public static uint GlId(GpuBuffer buffer) => buffer.IsNull ? 0 : Gl?.GlId(buffer) ?? 0;

    /// <summary>raylib's pixel format for a device format (what its texture structs carry; depth is raylib's 19).</summary>
    public static PixelFormat RaylibFormat(TextureFormat format) => format switch
    {
        TextureFormat.Rgba16F => PixelFormat.UncompressedR16G16B16A16,
        TextureFormat.Rgba32F => PixelFormat.UncompressedR32G32B32A32,
        TextureFormat.R32F => PixelFormat.UncompressedR32,
        TextureFormat.R8 => PixelFormat.UncompressedGrayscale,
        TextureFormat.Depth24 or TextureFormat.Depth32F => (PixelFormat)19,
        _ => PixelFormat.UncompressedR8G8B8A8,
    };

    /// <summary>
    /// The device format a decoded image uploads as, converting the image in place when needed (CPU only, so a worker
    /// may call it): 8-bit images of any layout become RGBA8 (raylib's grey, grey+alpha and RGB textures sample the same
    /// values through their swizzles), float images keep their precision (R32 → R32F, three-channel → RGBA32F).
    /// </summary>
    /// <exception cref="NotSupportedException">A compressed format.</exception>
    public static TextureFormat ToDeviceFormat(ref Image image)
    {
        switch (image.Format)
        {
            case PixelFormat.UncompressedR8G8B8A8: return TextureFormat.Rgba8;
            case PixelFormat.UncompressedR32: return TextureFormat.R32F;
            case PixelFormat.UncompressedR32G32B32A32: return TextureFormat.Rgba32F;
            case PixelFormat.UncompressedR16G16B16A16: return TextureFormat.Rgba16F;
            case PixelFormat.UncompressedR32G32B32 or PixelFormat.UncompressedR16 or PixelFormat.UncompressedR16G16B16:
                Raylib.ImageFormat(ref image, PixelFormat.UncompressedR32G32B32A32);
                return TextureFormat.Rgba32F;
            case PixelFormat.UncompressedGrayscale or PixelFormat.UncompressedGrayAlpha or PixelFormat.UncompressedR5G6B5
                or PixelFormat.UncompressedR8G8B8 or PixelFormat.UncompressedR5G5B5A1 or PixelFormat.UncompressedR4G4B4A4:
                Raylib.ImageFormat(ref image, PixelFormat.UncompressedR8G8B8A8);
                return TextureFormat.Rgba8;
            default:
                throw new NotSupportedException($"Images in raylib's pixel format {image.Format} can't be uploaded.");
        }
    }

    /// <summary>Uploads level 0 of a decoded image (already converted by <see cref="ToDeviceFormat"/>) as a new texture.</summary>
    public static GpuTexture CreateTexture(in Image image, TextureFormat format, in SamplerDesc sampler, string? name = null)
    {
        var bytes = image.Width * image.Height * format.BytesPerPixel();
        return CreateTexture(image.Width, image.Height, format, new ReadOnlySpan<byte>(image.Data, bytes), sampler, 1, name);
    }

    // ---------------------------------------------------------------- render targets

    /// <summary>
    /// Creates an off-screen target on the device: a colour texture of <paramref name="color"/> (none for
    /// <see cref="TextureFormat.None"/>, a depth-only target) with <paramref name="colorMips"/> levels, and a depth
    /// texture of <paramref name="depth"/> (or none). Returns the raylib struct for <c>BeginTextureMode</c> (its
    /// <c>Texture</c> carries the size even without a colour texture, as raylib's viewport needs), or an empty one
    /// (id 0) if the driver refused the attachments. Free it with <see cref="DestroyRenderTexture"/>.
    /// </summary>
    public static RlRenderTexture CreateRenderTexture(int width, int height, TextureFormat color, TextureFormat depth, in SamplerDesc colorSampler,
        int colorMips = 1, string? name = null)
    {
        var device = Device;
        var gl = Gl ?? throw new InvalidOperationException("Render targets need the GL device until the renderers are ported (S8).");
        var colorTexture = default(GpuTexture);
        var depthTexture = default(GpuTexture);
        if (color != TextureFormat.None)
        {
            colorTexture = Register(device.CreateTexture(new TextureDesc(width, height, color, TextureUsage.Sampled | TextureUsage.RenderTarget, colorMips, Name: name)));
            device.SetTextureSampler(colorTexture, colorSampler);
        }
        if (depth != TextureFormat.None)
            depthTexture = device.CreateTexture(new TextureDesc(width, height, depth, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: name == null ? null : name + " depth"));
        uint framebuffer;
        try
        {
            framebuffer = gl.GlFramebuffer(colorTexture, depthTexture);
        }
        catch (InvalidOperationException)
        {
            Destroy(colorTexture);
            Destroy(depthTexture);
            return default;
        }
        TargetsByFramebuffer[framebuffer] = (colorTexture, depthTexture);
        var texture = colorTexture.IsNull
            ? new RlTexture { Width = width, Height = height, Mipmaps = 1, Format = PixelFormat.UncompressedR8G8B8A8 }
            : AsRaylib(colorTexture);
        var depthStruct = depthTexture.IsNull
            ? default
            : new RlTexture { Id = gl.GlId(depthTexture), Width = width, Height = height, Mipmaps = 1, Format = (PixelFormat)19 };
        return new RlRenderTexture { Id = framebuffer, Texture = texture, Depth = depthStruct };
    }

    /// <summary>The device textures behind a target made by <see cref="CreateRenderTexture"/>.</summary>
    public static bool TryGetRenderTexture(in RlRenderTexture target, out GpuTexture color, out GpuTexture depth)
    {
        var found = TargetsByFramebuffer.TryGetValue(target.Id, out var entry);
        (color, depth) = entry;
        return found;
    }

    /// <summary>
    /// Frees a target made by <see cref="CreateRenderTexture"/>: destroys its textures (the framebuffer goes with them
    /// at the end of the frame). Unknown or empty targets are ignored.
    /// </summary>
    public static void DestroyRenderTexture(in RlRenderTexture target)
    {
        if (target.Id == 0 || !TargetsByFramebuffer.Remove(target.Id, out var entry)) return;
        Destroy(entry.Color);
        Destroy(entry.Depth);
    }

    /// <summary>
    /// The texture of a render target after its colour mipmaps are generated (raylib's <c>GenTextureMipmaps</c> plus a
    /// trilinear filter): the target must have been created with <see cref="FullMipLevels"/> colour levels.
    /// </summary>
    public static RlTexture MipmapTrilinear(in RlRenderTexture target)
    {
        if (!TryGetRenderTexture(target, out var color, out _) || color.IsNull) return target.Texture;
        var device = Device;
        GenerateMipmaps(color);
        device.SetTextureSampler(color, Trilinear(device.TextureSampler(color), device.Describe(color).MipLevels));
        return AsRaylib(color);
    }

    // ---------------------------------------------------------------- meshes

    /// <summary>
    /// Puts a mesh raylib uploaded itself (its generators, <c>LoadModel</c>, <c>UploadMesh</c>) on the device: its
    /// vertex and index buffers (<c>vboId[0..6]</c>) become device buffers the device owns and deletes. The VAO stays
    /// raylib's, for the passes that still draw with <c>DrawMesh</c> (until S11). Free it with <see cref="UnloadMesh"/>.
    /// </summary>
    public static MeshGpu AdoptMesh(in RlMesh mesh, bool dynamic)
    {
        var gl = Gl ?? throw new InvalidOperationException("Adopting raylib meshes needs the GL device.");
        var gpu = new MeshGpu { Vao = mesh.VaoId, VertexCount = mesh.VertexCount, Dynamic = dynamic };
        if (mesh.VboId != null)
            for (var slot = 0; slot < MeshSlots; slot++)
            {
                var id = mesh.VboId[slot];
                if (id == 0) continue;
                var index = slot == IndexSlot;
                var size = index ? mesh.TriangleCount * 3 * sizeof(ushort) : mesh.VertexCount * MeshGpu.SlotFormat(slot).Size();
                var buffer = gl.AdoptBuffer(id, new BufferDesc(size, index ? BufferUsage.Index : BufferUsage.Vertex, dynamic, "mesh"), owned: true);
                if (index)
                {
                    gpu.Indices = buffer;
                    gpu.IndexCount = mesh.TriangleCount * 3;
                }
                else gpu.Streams[slot] = buffer;
            }
        if (mesh.VaoId != 0) MeshesByVao[mesh.VaoId] = gpu;
        return gpu;
    }

    /// <summary>
    /// Uploads a mesh's CPU arrays (positions — or <c>animVertices</c> when set — texcoords, normals, colours,
    /// tangents, texcoords2 and 16-bit indices) into device buffers, one stream per attribute, and builds the raylib VAO
    /// over them that <c>DrawMesh</c> binds, with raylib's <c>UploadMesh</c> attribute locations and defaults. Sets
    /// <c>vaoId</c>/<c>vboId</c> the way <c>UploadMesh</c> does (the buffers in <c>vboId</c> are the device's).
    /// </summary>
    public static MeshGpu UploadMesh(ref RlMesh mesh, bool dynamic)
    {
        if (mesh.VaoId != 0) throw new InvalidOperationException("The mesh is already uploaded.");
        var device = Device;
        var gpu = new MeshGpu { VertexCount = mesh.VertexCount, Dynamic = dynamic };
        var n = mesh.VertexCount;
        void* positions = mesh.AnimVertices != null ? mesh.AnimVertices : mesh.Vertices;
        void* normals = mesh.AnimNormals != null ? mesh.AnimNormals : mesh.Normals;
        Span<nint> data = [(nint)positions, (nint)mesh.TexCoords, (nint)normals, (nint)mesh.Colors, (nint)mesh.Tangents, (nint)mesh.TexCoords2];
        for (var slot = 0; slot < IndexSlot; slot++)
        {
            if (data[slot] == 0 && slot != 0) continue;
            var bytes = n * MeshGpu.SlotFormat(slot).Size();
            gpu.Streams[slot] = device.CreateBuffer(new BufferDesc(bytes, BufferUsage.Vertex, dynamic, "mesh"),
                data[slot] == 0 ? default : new ReadOnlySpan<byte>((void*)data[slot], bytes));
        }
        if (mesh.Indices != null)
        {
            var count = mesh.TriangleCount * 3;
            gpu.Indices = device.CreateBuffer(new BufferDesc(count * sizeof(ushort), BufferUsage.Index, dynamic, "mesh indices"),
                new ReadOnlySpan<byte>(mesh.Indices, count * sizeof(ushort)));
            gpu.IndexCount = count;
        }
        gpu.Vao = BuildVao(gpu);
        mesh.VaoId = gpu.Vao;
        // raylib frees vboId in UnloadMesh after deleting MAX_MESH_VERTEX_BUFFERS entries (7, or 9 in a GPU-skinning
        // build): allocate more than either, zeroed (MemAlloc is calloc), so it only ever sees ids it may delete.
        mesh.VboId = (uint*)Raylib.MemAlloc(VboIdCapacity * sizeof(uint));
        for (var slot = 0; slot < IndexSlot; slot++) mesh.VboId[slot] = GlId(gpu.Streams[slot]);
        mesh.VboId[IndexSlot] = GlId(gpu.Indices);
        MeshesByVao[gpu.Vao] = gpu;
        return gpu;
    }

    /// <summary>
    /// Uploads a mesh with 32-bit indices (more than 65,535 vertices) into device buffers: one stream per attribute
    /// from <paramref name="positions"/>, <paramref name="normals"/> and <paramref name="uvs"/> (texcoords 0 when
    /// empty), and a <see cref="IndexFormat.UInt32"/> index buffer. The device draws it indexed (S7a);
    /// <paramref name="mesh"/> keeps raylib's CPU arrays (for picking and bounds) and gets a raylib VAO over the
    /// device's buffers with the 32-bit index buffer bound, which <see cref="MeshDraw.DrawRaylib"/> draws on raylib's
    /// path.
    /// </summary>
    public static MeshGpu UploadMesh32(ref RlMesh mesh, ReadOnlySpan<System.Numerics.Vector3> positions, ReadOnlySpan<System.Numerics.Vector3> normals,
        ReadOnlySpan<System.Numerics.Vector2> uvs, ReadOnlySpan<int> indices)
    {
        if (mesh.VaoId != 0) throw new InvalidOperationException("The mesh is already uploaded.");
        var device = Device;
        var n = positions.Length;
        var gpu = new MeshGpu { VertexCount = n, IndexCount = indices.Length, IndexFormat = IndexFormat.UInt32 };
        gpu.Streams[0] = device.CreateBuffer(new BufferDesc(n * 12, BufferUsage.Vertex, Name: "mesh"), System.Runtime.InteropServices.MemoryMarshal.AsBytes(positions));
        // Without uvs the texcoords are 0, as Meshes' 16-bit path stores them (a buffer's contents start undefined).
        var texcoords = uvs.Length == n ? System.Runtime.InteropServices.MemoryMarshal.AsBytes(uvs) : new byte[n * 8];
        gpu.Streams[1] = device.CreateBuffer(new BufferDesc(n * 8, BufferUsage.Vertex, Name: "mesh"), texcoords);
        gpu.Streams[2] = device.CreateBuffer(new BufferDesc(n * 12, BufferUsage.Vertex, Name: "mesh"), System.Runtime.InteropServices.MemoryMarshal.AsBytes(normals));
        gpu.Indices = device.CreateBuffer(new BufferDesc(indices.Length * sizeof(int), BufferUsage.Index, Name: "mesh indices (32-bit)"),
            System.Runtime.InteropServices.MemoryMarshal.AsBytes(indices));
        if (Gl != null)
        {
            gpu.Vao = BuildVao(gpu);
            mesh.VaoId = gpu.Vao;
            mesh.VboId = (uint*)Raylib.MemAlloc(VboIdCapacity * sizeof(uint));
            for (var slot = 0; slot < IndexSlot; slot++) mesh.VboId[slot] = GlId(gpu.Streams[slot]);
            mesh.VboId[IndexSlot] = GlId(gpu.Indices);
            MeshesByVao[gpu.Vao] = gpu;
        }
        return gpu;
    }

    /// <summary>The device side of a mesh made by <see cref="AdoptMesh"/> or <see cref="UploadMesh"/>, by its raylib VAO.</summary>
    public static bool TryGet(uint vao, out MeshGpu gpu) => MeshesByVao.TryGetValue(vao, out gpu!);

    /// <summary>
    /// Frees a mesh: destroys its device buffers (deferred to the end of the frame), then lets raylib delete the VAO and
    /// free the CPU arrays (<c>UnloadMesh</c>, with the device's slots of <c>vboId</c> cleared so raylib skips them).
    /// A mesh the device doesn't know is unloaded by raylib as before.
    /// </summary>
    public static void UnloadMesh(RlMesh mesh)
    {
        ForgetBuffers(mesh);
        Raylib.UnloadMesh(mesh);
    }

    /// <summary>Destroys the device buffers of a mesh and clears them from its <c>vboId</c>, leaving its VAO and CPU arrays.</summary>
    public static void ForgetBuffers(in RlMesh mesh)
    {
        if (mesh.VaoId == 0 || !MeshesByVao.Remove(mesh.VaoId, out var gpu)) return;
        foreach (var stream in gpu.Streams) Destroy(stream);
        Destroy(gpu.Indices);
        if (mesh.VboId != null)
            for (var slot = 0; slot < MeshSlots; slot++) mesh.VboId[slot] = 0;
    }

    /// <summary>
    /// Writes new vertex data into one of a mesh's streams (raylib's <c>UpdateMeshBuffer</c>), on the frame's command
    /// list or at load time.
    /// </summary>
    public static void UpdateStream(in RlMesh mesh, int slot, ReadOnlySpan<byte> data, int offset = 0)
    {
        if (TryGet(mesh.VaoId, out var gpu) && !gpu.Streams[slot].IsNull) Upload(gpu.Streams[slot], offset, data);
    }

    /// <summary>
    /// raylib's <c>UploadMesh</c> VAO over the device's buffers: each present stream at its location, the absent ones
    /// disabled with raylib's default values (texcoord 0, normal +Z, colour white, tangent +X, texcoord2 0), and the
    /// index buffer bound to the VAO.
    /// </summary>
    private static uint BuildVao(MeshGpu gpu)
    {
        var vao = Rlgl.LoadVertexArray();
        Rlgl.EnableVertexArray(vao);
        for (var slot = 0; slot < IndexSlot; slot++)
        {
            var location = (uint)slot;
            if (!gpu.Streams[slot].IsNull)
            {
                Rlgl.EnableVertexBuffer(GlId(gpu.Streams[slot]));
                var (size, type, normalized) = slot switch
                {
                    1 or 5 => (2, 0x1406, false),
                    0 or 2 => (3, 0x1406, false),
                    3 => (4, 0x1401, true),
                    _ => (4, 0x1406, false),
                };
                Rlgl.SetVertexAttribute(location, size, type, normalized, 0, 0);
                Rlgl.EnableVertexAttribute(location);
                continue;
            }
            Span<float> value = slot switch
            {
                2 => [0f, 0f, 1f],
                3 => [1f, 1f, 1f, 1f],
                4 => [1f, 0f, 0f, 1f],
                _ => [0f, 0f],
            };
            var kind = value.Length switch { 2 => ShaderAttributeDataType.Vec2, 3 => ShaderAttributeDataType.Vec3, _ => ShaderAttributeDataType.Vec4 };
            fixed (float* v = value) Rlgl.SetVertexAttributeDefault((int)location, v, (int)kind, value.Length);
            Rlgl.DisableVertexAttribute(location);
        }
        if (!gpu.Indices.IsNull) Rlgl.EnableVertexBufferElement(GlId(gpu.Indices));
        Rlgl.DisableVertexArray();
        return vao;
    }
}

/// <summary>
/// The device side of a mesh (M19 S4): one buffer per attribute stream in raylib's non-interleaved layout and an index
/// buffer (16- or 32-bit), which <see cref="MeshDraw"/> binds through <see cref="Layout"/> (or
/// <see cref="InstancedLayout"/>) and <see cref="Bind"/> (S7a), plus the raylib VAO over the same buffers that
/// raylib's <c>DrawMesh</c> binds on the paths not ported yet (until S11).
/// </summary>
internal sealed class MeshGpu
{
    /// <summary>The stream buffers by raylib slot (0 position, 1 texcoord, 2 normal, 3 colour, 4 tangent, 5 texcoord2); null when absent.</summary>
    public readonly GpuBuffer[] Streams = new GpuBuffer[GpuInterop.IndexSlot];

    /// <summary>The index buffer, or null for a non-indexed mesh.</summary>
    public GpuBuffer Indices;

    /// <summary>The index type: 16-bit for raylib's meshes, 32-bit for meshes of more than 65,535 vertices (S7a).</summary>
    public IndexFormat IndexFormat = IndexFormat.UInt16;

    private VertexLayout? _layout, _instanced, _skinned, _skinnedInstanced;

    /// <summary>The per-instance stream after a mesh's streams: <see cref="InstanceData"/> (the model matrix at 10..13, the tint at 14, the bone offset at 15).</summary>
    public static readonly VertexStream InstanceStream = new(MeshDraw.InstanceStride, true,
        new VertexAttribute((int)InstancedDrawer.TransformLocation, VertexFormat.Float4, 0),
        new VertexAttribute((int)InstancedDrawer.TransformLocation + 1, VertexFormat.Float4, 16),
        new VertexAttribute((int)InstancedDrawer.TransformLocation + 2, VertexFormat.Float4, 32),
        new VertexAttribute((int)InstancedDrawer.TransformLocation + 3, VertexFormat.Float4, 48),
        new VertexAttribute((int)InstancedDrawer.ColorLocation, VertexFormat.UByte4Norm, 64),
        new VertexAttribute((int)InstancedDrawer.BoneOffsetLocation, VertexFormat.Float, 68));

    /// <summary>Bytes per vertex of <see cref="BoneStream"/>.</summary>
    public const int BoneStride = 20;

    /// <summary>
    /// GPU skinning's per-vertex bone stream (S7c), after the mesh's streams in skinned layouts: raylib's u8×4 bone
    /// indices at location 6 (read as floats 0..255), then its float×4 weights at location 7, interleaved.
    /// </summary>
    public static readonly VertexStream BoneStream = new(BoneStride, false,
        new VertexAttribute((int)GpuSkinning.IndicesLocation, VertexFormat.UByte4, 0),
        new VertexAttribute((int)GpuSkinning.WeightsLocation, VertexFormat.Float4, 4));

    /// <summary>The bone stream GPU skinning added (<see cref="GpuSkinning.EnsureBoneAttributes"/>), or null.</summary>
    public GpuBuffer Bones;

    /// <summary>Vertices and indices.</summary>
    public int VertexCount, IndexCount;

    /// <summary>Whether the streams are rewritten often (CPU skinning).</summary>
    public bool Dynamic;

    /// <summary>The raylib VAO over the buffers (transitional).</summary>
    public uint Vao;

    /// <summary>The attribute format of raylib slot <paramref name="slot"/>.</summary>
    public static VertexFormat SlotFormat(int slot) => slot switch
    {
        0 or 2 => VertexFormat.Float3,
        1 or 5 => VertexFormat.Float2,
        3 => VertexFormat.UByte4Norm,
        _ => VertexFormat.Float4,
    };

    /// <summary>
    /// The vertex layout of the present streams, in slot order (stream i of the layout is the i-th present slot). Made
    /// on first use and kept: set <see cref="Streams"/> before drawing.
    /// </summary>
    public VertexLayout Layout => _layout ??= MakeLayout(false, false);

    /// <summary><see cref="Layout"/> followed by <see cref="InstanceStream"/> (instanced draws).</summary>
    public VertexLayout InstancedLayout => _instanced ??= MakeLayout(true, false);

    /// <summary><see cref="Layout"/> followed by <see cref="BoneStream"/> (GPU-skinned draws; needs <see cref="Bones"/>).</summary>
    public VertexLayout SkinnedLayout => _skinned ??= MakeLayout(false, true);

    /// <summary><see cref="SkinnedLayout"/> followed by <see cref="InstanceStream"/> (skinned instancing: the bone offset per instance).</summary>
    public VertexLayout SkinnedInstancedLayout => _skinnedInstanced ??= MakeLayout(true, true);

    /// <summary>The layout of a draw: plain or instanced, with or without the bone stream.</summary>
    public VertexLayout LayoutFor(bool instanced, bool skinned) =>
        skinned ? instanced ? SkinnedInstancedLayout : SkinnedLayout : instanced ? InstancedLayout : Layout;

    private VertexLayout MakeLayout(bool instanced, bool skinned)
    {
        var streams = new List<VertexStream>(GpuInterop.IndexSlot + 2);
        for (var slot = 0; slot < Streams.Length; slot++)
            if (!Streams[slot].IsNull) streams.Add(new VertexStream(0, false, new VertexAttribute(slot, SlotFormat(slot))));
        if (skinned) streams.Add(BoneStream);
        if (instanced) streams.Add(InstanceStream);
        return new VertexLayout([.. streams]);
    }

    /// <summary>
    /// Fills <paramref name="slices"/> with the present streams in <see cref="Layout"/> order, then the bone stream when
    /// <paramref name="skinned"/> (<see cref="SkinnedLayout"/> order); returns how many.
    /// </summary>
    public int Bind(Span<BufferSlice> slices, bool skinned = false)
    {
        var n = 0;
        for (var slot = 0; slot < Streams.Length; slot++)
            if (!Streams[slot].IsNull)
                slices[n++] = new BufferSlice(Streams[slot], 0, VertexCount * SlotFormat(slot).Size());
        if (skinned) slices[n++] = new BufferSlice(Bones, 0, VertexCount * BoneStride);
        return n;
    }
}

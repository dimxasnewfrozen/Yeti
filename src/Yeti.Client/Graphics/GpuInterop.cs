using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Yeti.Backend;

namespace Yeti.Graphics;

/// <summary>
/// The client's GPU resources on the device (M19, D-073): textures, render targets, shadow and decal depth buffers,
/// mesh, instance and bone buffers are created, uploaded and destroyed through <see cref="IGpuDevice"/>, and the CPU
/// importers (<see cref="IAssetImporters"/>) that decode what they are made from. Main thread only.
/// </summary>
/// <remarks>
/// <para>The device is process-wide here because the backend's GPU context is: the runner attaches it when the window
/// opens on a GPU backend and detaches it when it closes. The importers are the backend's (<see cref="ClientBackend"/>),
/// raylib's by default.</para>
/// <para><b>Uploads.</b> At load time (between frames) data goes up through the device's <c>Upload*</c> calls; during a
/// frame (a render system creating a texture, a per-frame bone or instance upload) through the frame's command list,
/// before any pass reads it (D-073). <see cref="Upload(GpuTexture, in TextureRegion, ReadOnlySpan{byte})"/> and its
/// overloads pick the path.</para>
/// </remarks>
internal static class GpuInterop
{
    private static IGpuDevice? _device;
    private static FrameRecorder? _recorder;
    private static IAssetImporters? _importers;
    private static GpuTexture _defaultFont;
    private static GpuBuffer _quadIndices;
    private static volatile int _formats; // TextureFormat bits the attached device supports: read by loader workers

    /// <summary>
    /// Whether the attached device supports <paramref name="format"/> (<see cref="IGpuDevice.SupportsFormat"/>, read
    /// once when it was attached). Safe on any thread, so loader workers can pick compressed or CPU-decoded uploads; false
    /// without a device.
    /// </summary>
    public static bool SupportsFormat(TextureFormat format) => (_formats & (1 << (int)format)) != 0;

    /// <summary>Whether a device is attached (a window is open on a GPU backend).</summary>
    public static bool HasDevice => _device != null;

    /// <summary>
    /// The frame recorder (M23 A6, D-077): the runner's, which turns each frame's device work into one render graph. Set
    /// by the runner after <see cref="Attach"/>; null without a device.
    /// </summary>
    internal static FrameRecorder? Recorder
    {
        get => _recorder;
        set => _recorder = value;
    }

    /// <summary>
    /// The open frame's command list on <paramref name="device"/>: the frame recorder while it records a frame on the
    /// attached device (M23 A6: the frame runs as a render graph), else the device's own (<see cref="IGpuDevice.FrameCommands"/>:
    /// tests, and devices nothing records); null without a frame. Renderers get their command list here.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ICommandList? Commands(IGpuDevice? device)
    {
        if (device == null) return null;
        return _recorder is { Recording: true } recorder && ReferenceEquals(recorder.Device.V1, device) ? recorder : device.FrameCommands;
    }

    /// <summary>The attached device.</summary>
    /// <exception cref="InvalidOperationException">No device: the window isn't open, or the backend has no GPU.</exception>
    public static IGpuDevice Device => _device ?? throw new InvalidOperationException(
        "GPU resources need the window and its GPU device: create them in app.OnStartup or in a system, not while building the app.");

    /// <summary>
    /// The CPU importers assets decode with: the backend's (set by <c>ClientPlugin</c>), else the default backend's
    /// (<see cref="Client.DefaultBackend"/>), so loaders built without a plugin (tests) decode too.
    /// </summary>
    public static IAssetImporters Importers
    {
        get => _importers ??= DefaultImporters();
        set => _importers = value;
    }

    [MethodImpl(MethodImplOptions.NoInlining)] // an app on another backend never loads the default backend's assemblies
    private static IAssetImporters DefaultImporters() => Client.DefaultBackend.CreateImporters();

    /// <summary>Attaches the window's device (the runner, once the window is open) and puts the default font's atlas on it.</summary>
    internal static void Attach(IGpuDevice device)
    {
        _device = device;
        Anisotropy = 1;
        MipBias = 0f;
        DetailTextures.Clear();
        var formats = 0;
        foreach (var format in Enum.GetValues<TextureFormat>())
            if (device.SupportsFormat(format)) formats |= 1 << (int)format;
        _formats = formats;
        _defaultFont = default;
        _quadIndices = CreateQuadIndices(device); // at load time: SDL3 can't upload inside the pass that first draws with it
        if (Importers.DefaultFont is { } font)
            _defaultFont = CreateTexture(font.Font.Atlas, new SamplerDesc(Filter.Nearest, Filter.Nearest), "default font");
    }

    /// <summary>Detaches <paramref name="device"/> if it is the attached one (the runner, before disposing it).</summary>
    internal static void Detach(IGpuDevice device)
    {
        if (!ReferenceEquals(_device, device)) return;
        if (!_defaultFont.IsNull) device.Destroy(_defaultFont);
        if (!_quadIndices.IsNull) device.Destroy(_quadIndices);
        _device = null;
        _recorder = null;
        _formats = 0;
        _defaultFont = default;
        _quadIndices = default;
    }

    // ---------------------------------------------------------------- the default font and shapes (S6, S11)

    /// <summary>The default font's atlas on the attached device (null without one, or on a backend without a default font).</summary>
    public static GpuTexture DefaultFontTexture => _defaultFont;

    /// <summary>
    /// What untextured 2D shapes sample on <paramref name="device"/>: on the attached device, the white rectangle in the
    /// default font's atlas raylib's <c>InitWindow</c> picked (so shapes and text batch together; its rectangle depends
    /// on MSAA); elsewhere, or without it, the white texture.
    /// </summary>
    public static ShapesTexture ShapesTexture(IGpuDevice device)
    {
        if (!ReferenceEquals(device, _device) || _defaultFont.IsNull || Importers.DefaultFont is not { } font || font.ShapesRect.Width <= 0)
            return new ShapesTexture(device.White, 1, 1, new Rect(0, 0, 1, 1));
        return new ShapesTexture(_defaultFont, font.Font.Atlas.Width, font.Font.Atlas.Height, font.ShapesRect);
    }

    /// <summary>
    /// The attached device's quad index buffer (<see cref="CreateQuadIndices"/>), created when it was attached; null
    /// without a device.
    /// </summary>
    public static GpuBuffer QuadIndices => _quadIndices;

    /// <summary>
    /// Creates rlgl's quad index buffer on <paramref name="device"/>: <see cref="Batch2D.BufferElements"/> quads as two
    /// triangles each (0 1 2, 0 2 3), 32-bit. Its data is uploaded with it, so call it outside render passes (load time,
    /// or between passes).
    /// </summary>
    public static GpuBuffer CreateQuadIndices(IGpuDevice device)
    {
        var indices = new uint[Batch2D.BufferElements * 6];
        for (uint i = 0, k = 0; i < indices.Length; i += 6, k++)
        {
            indices[i] = 4 * k;
            indices[i + 1] = 4 * k + 1;
            indices[i + 2] = 4 * k + 2;
            indices[i + 3] = 4 * k;
            indices[i + 4] = 4 * k + 2;
            indices[i + 5] = 4 * k + 3;
        }
        return device.CreateBuffer(new BufferDesc(indices.Length * sizeof(uint), BufferUsage.Index, Name: "batch2d indices"),
            MemoryMarshal.AsBytes(indices.AsSpan()));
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
        if (Commands(device) is { } commands) commands.GenerateMipmaps(texture);
        else device.UploadMipmaps(texture);
    }

    /// <summary>Copies a region between textures, on the frame's command list or at load time.</summary>
    public static void Copy(in TextureCopy copy)
    {
        var device = Device;
        if (Commands(device) is { } commands) commands.CopyTexture(copy);
        else device.UploadCopy(copy);
    }

    // ---------------------------------------------------------------- uniforms

    /// <summary>
    /// Pushes a program's uniforms on the open frame's command list (the device applies them at the program's next
    /// draw). False when there is no device or no open frame: the program keeps them for its next push
    /// (<see cref="GpuProgram"/>).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    public static bool Push(UniformBlock block)
    {
        if (Commands(_device) is not { } commands) return false;
        commands.PushUniforms(block);
        return true;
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
        var f = filter == TextureFilter.Point ? Filter.Nearest : Filter.Linear;
        var mip = mipLevels <= 1 ? MipFilter.None : filter == TextureFilter.Trilinear ? MipFilter.Linear : MipFilter.Nearest;
        return current with { MinFilter = f, MagFilter = f, MipFilter = mip };
    }

    /// <summary>raylib's trilinear filter (<c>TEXTURE_FILTER_TRILINEAR</c>), keeping <paramref name="current"/>'s wrapping.</summary>
    public static SamplerDesc Trilinear(in SamplerDesc current, int mipLevels) => current with
    {
        MinFilter = Filter.Linear,
        MagFilter = Filter.Linear,
        MipFilter = mipLevels > 1 ? MipFilter.Linear : MipFilter.None,
    };

    /// <summary>
    /// The anisotropic filtering level (1 off, up to 16) <see cref="Anisotropic"/> gives eligible samplers: the
    /// <see cref="RenderQuality.Anisotropy"/> the <see cref="AnisotropySystem"/> applied last. 1 when a device is attached.
    /// </summary>
    public static int Anisotropy { get; set; } = 1;

    /// <summary>
    /// Whether <paramref name="desc"/> may be filtered anisotropically: a colour lookup with linear minification and
    /// mipmaps that tiles (repeats or mirrors on both axes). Clamped lookups (post-processing, UI, atlases, LUTs) and
    /// depth comparisons (shadows) never are.
    /// </summary>
    public static bool AnisotropyEligible(in SamplerDesc desc) =>
        desc.MinFilter == Filter.Linear && desc.MipFilter != MipFilter.None && desc.Compare == CompareOp.Always
        && desc.WrapU != WrapMode.Clamp && desc.WrapV != WrapMode.Clamp;

    /// <summary>
    /// The mip bias (M24, D-078 crisp addendum) <see cref="Anisotropic"/> gives eligible samplers: negative while a camera
    /// resolves with temporal anti-aliasing (<see cref="TemporalAntiAliasing.MipBias"/>), whose jitter averages the finer
    /// levels into detail instead of shimmer; 0 without it. The <see cref="AnisotropySystem"/> applies the
    /// <see cref="TemporalMipBias"/> the post-processor asked for last frame. 0 when a device is attached.
    /// </summary>
    public static float MipBias { get; set; }

    /// <summary>
    /// The mip bias the post-processor asks for this frame: <see cref="TemporalAntiAliasing.MipBias"/> plus
    /// log2(render / output size) of a camera that resolves with temporal anti-aliasing, the most negative of them; 0
    /// when none does. Reset to 0 as each frame's post-processing starts.
    /// </summary>
    public static float TemporalMipBias { get; set; }

    /// <summary>
    /// Device textures outside <see cref="Textures"/> whose samplers follow <see cref="Anisotropy"/> and
    /// <see cref="MipBias"/> too (imported models' material textures, M24): registered when they are made, removed when
    /// they are destroyed. Main thread only.
    /// </summary>
    internal static HashSet<GpuTexture> DetailTextures { get; } = [];

    /// <summary>
    /// <paramref name="desc"/> with <see cref="Anisotropy"/> and <see cref="MipBias"/> when it is eligible
    /// (<see cref="AnisotropyEligible"/>), else with neither.
    /// </summary>
    public static SamplerDesc Anisotropic(in SamplerDesc desc)
    {
        var eligible = AnisotropyEligible(desc);
        return desc with
        {
            MaxAnisotropy = eligible ? Math.Clamp(Anisotropy, 1, SamplerDesc.MaxAnisotropyLimit) : 1,
            MipLodBias = eligible && float.IsFinite(MipBias) ? Math.Clamp(MipBias, -SamplerDesc.MaxMipLodBias, SamplerDesc.MaxMipLodBias) : 0f,
        };
    }

    /// <summary>The repeat, trilinear sampler for tiling textures (terrain layers) at the current <see cref="Anisotropy"/>.</summary>
    public static SamplerDesc TiledTrilinear => Anisotropic(SamplerDesc.TiledTrilinear);

    /// <summary>Creates a sampled texture and uploads <paramref name="pixels"/> (rows top-down) into level 0 when given.</summary>
    public static GpuTexture CreateTexture(int width, int height, TextureFormat format, ReadOnlySpan<byte> pixels, in SamplerDesc sampler,
        int mipLevels = 1, string? name = null)
    {
        var device = Device;
        var texture = device.CreateTexture(new TextureDesc(width, height, format, TextureUsage.Sampled, mipLevels, Name: name));
        device.SetTextureSampler(texture, sampler);
        if (!pixels.IsEmpty) Upload(texture, new TextureRegion(0, 0, width, height), pixels);
        return texture;
    }

    /// <summary>Uploads a decoded image (level 0) as a new texture.</summary>
    public static GpuTexture CreateTexture(ImageData image, in SamplerDesc sampler, string? name = null) =>
        CreateTexture(image.Width, image.Height, image.Format, image.Pixels, sampler, 1, name);

    /// <summary>Sets a texture's filter the way raylib's <c>SetTextureFilter</c> does, keeping its wrapping.</summary>
    public static void SetFilter(GpuTexture texture, TextureFilter filter)
    {
        if (texture.IsNull || _device is not { } device) return;
        device.SetTextureSampler(texture, Anisotropic(WithFilter(device.TextureSampler(texture), filter, device.Describe(texture).MipLevels)));
    }

    /// <summary>Destroys a texture (deferred to the end of the frame); a null handle or no device is a no-op.</summary>
    public static void Destroy(GpuTexture texture)
    {
        if (!texture.IsNull) _device?.Destroy(texture);
    }

    /// <summary>Destroys a buffer (deferred to the end of the frame); a null handle or no device is a no-op.</summary>
    public static void Destroy(GpuBuffer buffer)
    {
        if (!buffer.IsNull) _device?.Destroy(buffer);
    }

    // ---------------------------------------------------------------- render targets

    /// <summary>
    /// Creates an off-screen target on the device (M19 S11: device textures only): a colour texture of
    /// <paramref name="color"/> (none for <see cref="TextureFormat.None"/>, a depth-only target) with
    /// <paramref name="colorMips"/> levels, and a depth texture of <paramref name="depth"/> (or none). Free it with
    /// <see cref="Destroy(in DeviceTarget)"/>.
    /// </summary>
    public static DeviceTarget CreateTarget(int width, int height, TextureFormat color, TextureFormat depth, in SamplerDesc colorSampler,
        int colorMips = 1, string? name = null)
    {
        var device = Device;
        var colorTexture = default(GpuTexture);
        var depthTexture = default(GpuTexture);
        if (color != TextureFormat.None)
        {
            colorTexture = device.CreateTexture(new TextureDesc(width, height, color, TextureUsage.Sampled | TextureUsage.RenderTarget, colorMips, Name: name));
            device.SetTextureSampler(colorTexture, colorSampler);
        }
        if (depth != TextureFormat.None)
            depthTexture = device.CreateTexture(new TextureDesc(width, height, depth, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: name == null ? null : name + " depth"));
        return new DeviceTarget(colorTexture, depthTexture, width, height);
    }

    /// <summary>Frees a target's textures (after the frame). An empty target is ignored.</summary>
    public static void Destroy(in DeviceTarget target)
    {
        Destroy(target.Color);
        Destroy(target.Depth);
    }

    /// <summary>
    /// Generates a target's colour mipmaps and samples it trilinearly (raylib's <c>GenTextureMipmaps</c> plus a
    /// trilinear filter): the target must have been created with <see cref="FullMipLevels"/> colour levels.
    /// </summary>
    public static void MipmapTrilinear(in DeviceTarget target)
    {
        if (target.Color.IsNull) return;
        var device = Device;
        GenerateMipmaps(target.Color);
        device.SetTextureSampler(target.Color, Trilinear(device.TextureSampler(target.Color), device.Describe(target.Color).MipLevels));
    }

    // ---------------------------------------------------------------- meshes

    /// <summary>
    /// Uploads a mesh's CPU arrays (positions, or <c>AnimVertices</c> when set, texcoords, normals, colours, tangents,
    /// texcoords2 and 16-bit indices) into device buffers, one stream per attribute, and sets <see cref="MeshData.Gpu"/>.
    /// Free it with <see cref="Destroy(MeshData)"/>.
    /// </summary>
    public static MeshGpu UploadMesh(MeshData mesh, bool dynamic)
    {
        if (mesh.Gpu != null) throw new InvalidOperationException("The mesh is already uploaded.");
        var device = Device;
        var n = mesh.VertexCount;
        var gpu = new MeshGpu { VertexCount = n, Dynamic = dynamic };
        Stream(device, gpu, 0, mesh.AnimVertices ?? mesh.Vertices, n, dynamic);
        Stream(device, gpu, 1, mesh.TexCoords, n, dynamic);
        Stream(device, gpu, 2, mesh.AnimNormals ?? mesh.Normals, n, dynamic);
        Stream(device, gpu, 3, mesh.Colors, n, dynamic);
        Stream(device, gpu, 4, mesh.Tangents, n, dynamic);
        Stream(device, gpu, 5, mesh.TexCoords2, n, dynamic);
        if (mesh.Indices != null)
        {
            var count = mesh.TriangleCount * 3;
            gpu.Indices = device.CreateBuffer(new BufferDesc(IndexBufferBytes(count, sizeof(ushort)), BufferUsage.Index, dynamic, "mesh indices"),
                MemoryMarshal.AsBytes(mesh.Indices.AsSpan(0, count)));
            gpu.IndexCount = count;
        }
        if (!dynamic) gpu.Meshlets = UploadMeshlets(device, mesh);
        mesh.Gpu = gpu;
        return gpu;
    }

    /// <summary>
    /// The bytes of an index buffer of <paramref name="count"/> indices of <paramref name="indexSize"/> bytes, rounded up to
    /// a whole 4-byte word (M23b B2): ray queries fetch 16-bit indices two per word, so an odd count would read past the end.
    /// </summary>
    internal static int IndexBufferBytes(int count, int indexSize) => (count * indexSize + 3) & ~3;

    /// <summary>
    /// The meshlet rendering settings the uploads follow (M23 A7; the client plugin sets them): null, or a mode of Off, makes
    /// no meshlet buffers.
    /// </summary>
    public static MeshletRendering? Meshlets { get; set; }

    /// <summary>
    /// The meshlet buffer of a static mesh (M23 A7, D-077) on a device that draws them (the native full tier with mesh
    /// shaders), when meshlets are on and it has at least <see cref="MeshletRendering.MinTriangles"/> triangles: its
    /// imported meshlets (<see cref="MeshData.Meshlets"/>, when they fit the mesh shader's limits) or ones built now.
    /// </summary>
    private static MeshletGpu? UploadMeshlets(IGpuDevice device, MeshData mesh)
    {
        if (Meshlets is not { Builds: true } settings || !MeshletsSupported(device) || mesh.Vertices == null || mesh.TriangleCount < Math.Max(1, settings.MinTriangles))
            return null;
        var data = mesh.Meshlets;
        if (data == null || data.MaxVertices > MeshletBuilder.MaxVertices || data.MaxTriangles > MeshletBuilder.MaxTriangles)
            data = mesh.Meshlets = MeshletBuilder.Build(mesh);
        if (data == null || data.Meshlets.Length == 0) return null;
        // M23b B0: without mesh shaders, the compute fallback draws the meshlets' triangles from the buffer's index section.
        var fallback = !MeshShadersUsable(device);
        var words = MeshletBuffer.Build(mesh, data, meshIndices: fallback);
        var buffer = device.CreateBuffer(new BufferDesc(words.Length * sizeof(uint), fallback ? BufferUsage.Storage | BufferUsage.Index : BufferUsage.Storage,
            Name: "meshlets"), MemoryMarshal.AsBytes(words.AsSpan()));
        var opaque = true;
        if (mesh.Colors is { } colors)
            for (var i = 3; i < mesh.VertexCount * 4 && opaque; i += 4) opaque = colors[i] == 255;
        return new MeshletGpu
        {
            Buffer = buffer, Count = data.Meshlets.Length, Imported = data.Imported, Cpu = data, OpaqueColors = opaque,
            IndexOffset = fallback ? (int)words[MeshletBuffer.MeshIndices] * sizeof(uint) : -1,
        };
    }

    /// <summary>
    /// Whether <paramref name="device"/> draws meshlets: contract v2's full tier with mesh shaders, or (M23b B0) with draw
    /// counts from buffers, through the compute + <c>drawIndexedIndirectCount</c> fallback.
    /// </summary>
    public static bool MeshletsSupported(IGpuDevice device) =>
        device is IGpuDevice2 { Caps2.IsFull: true } v2 && (v2.Caps2.Has(GpuFeatures2.MeshShaders) || v2.Caps2.Has(GpuFeatures2.DrawIndirectCount));

    /// <summary>
    /// Whether <paramref name="device"/> draws meshlets with mesh shaders: the full tier has them and the fallback isn't
    /// forced (<see cref="MeshletRendering.FallbackVariable"/>). Otherwise the compute fallback draws them.
    /// </summary>
    public static bool MeshShadersUsable(IGpuDevice device) =>
        device is IGpuDevice2 { Caps2.IsFull: true } v2 && v2.Caps2.Has(GpuFeatures2.MeshShaders) && !MeshletRendering.FallbackForced;

    private static void Stream<T>(IGpuDevice device, MeshGpu gpu, int slot, T[]? data, int vertices, bool dynamic) where T : unmanaged
    {
        if (data == null && slot != 0) return;
        var bytes = vertices * MeshGpu.SlotFormat(slot).Size();
        gpu.Streams[slot] = device.CreateBuffer(new BufferDesc(bytes, BufferUsage.Vertex, dynamic, "mesh"),
            data == null ? default : MemoryMarshal.AsBytes(data.AsSpan())[..bytes]);
    }

    /// <summary>
    /// Uploads a mesh with 32-bit indices (more than 65,535 vertices) into device buffers: one stream per attribute
    /// from <paramref name="positions"/>, <paramref name="normals"/> and <paramref name="uvs"/> (texcoords 0 when
    /// empty), and a <see cref="IndexFormat.UInt32"/> index buffer, and sets <paramref name="mesh"/>'s
    /// <see cref="MeshData.Gpu"/>. The CPU arrays of <paramref name="mesh"/> (for picking and bounds) are unindexed
    /// triangles.
    /// </summary>
    public static MeshGpu UploadMesh32(MeshData mesh, ReadOnlySpan<System.Numerics.Vector3> positions, ReadOnlySpan<System.Numerics.Vector3> normals,
        ReadOnlySpan<System.Numerics.Vector2> uvs, ReadOnlySpan<int> indices)
    {
        if (mesh.Gpu != null) throw new InvalidOperationException("The mesh is already uploaded.");
        var device = Device;
        var n = positions.Length;
        var gpu = new MeshGpu { VertexCount = n, IndexCount = indices.Length, IndexFormat = IndexFormat.UInt32 };
        gpu.Streams[0] = device.CreateBuffer(new BufferDesc(n * 12, BufferUsage.Vertex, Name: "mesh"), MemoryMarshal.AsBytes(positions));
        // Without uvs the texcoords are 0, as the 16-bit path stores them (a buffer's contents start undefined).
        var texcoords = uvs.Length == n ? MemoryMarshal.AsBytes(uvs) : new byte[n * 8];
        gpu.Streams[1] = device.CreateBuffer(new BufferDesc(n * 8, BufferUsage.Vertex, Name: "mesh"), texcoords);
        gpu.Streams[2] = device.CreateBuffer(new BufferDesc(n * 12, BufferUsage.Vertex, Name: "mesh"), MemoryMarshal.AsBytes(normals));
        gpu.Indices = device.CreateBuffer(new BufferDesc(indices.Length * sizeof(int), BufferUsage.Index, Name: "mesh indices (32-bit)"),
            MemoryMarshal.AsBytes(indices));
        mesh.Gpu = gpu;
        return gpu;
    }

    /// <summary>Destroys a mesh's device buffers (deferred to the end of the frame) and forgets them; the CPU arrays stay.</summary>
    public static void Destroy(MeshData mesh)
    {
        if (mesh.Gpu is not { } gpu) return;
        foreach (var stream in gpu.Streams) Destroy(stream);
        Destroy(gpu.Indices);
        if (gpu.Meshlets is { } meshlets) Destroy(meshlets.Buffer);
        if (gpu.RayTracing is { } rt) RayTracingScene.Release(rt); // M23b B1: its bottom level
        mesh.Gpu = null;
    }

    /// <summary>
    /// Writes new vertex data into one of a mesh's streams (raylib's <c>UpdateMeshBuffer</c>), on the frame's command
    /// list or at load time.
    /// </summary>
    public static void UpdateStream(MeshData mesh, int slot, ReadOnlySpan<byte> data, int offset = 0)
    {
        if (mesh.Gpu is { } gpu && !gpu.Streams[slot].IsNull) Upload(gpu.Streams[slot], offset, data);
    }
}

/// <summary>
/// An off-screen target on the device (M19 S11): a colour texture (null for a depth-only target) and a depth texture
/// (null for none), both <see cref="Width"/>×<see cref="Height"/>. Replaces raylib's <c>RenderTexture2D</c>.
/// </summary>
/// <param name="Color">The colour texture, or null.</param>
/// <param name="Depth">The depth texture, or null.</param>
/// <param name="Width">Width in pixels.</param>
/// <param name="Height">Height in pixels.</param>
internal readonly record struct DeviceTarget(GpuTexture Color, GpuTexture Depth, int Width, int Height)
{
    /// <summary>Whether the target exists (has a colour or depth texture).</summary>
    public bool IsValid => !Color.IsNull || !Depth.IsNull;

    /// <summary>The colour texture with its size, for drawing it.</summary>
    public TextureView Texture => new(Color, Width, Height);
}

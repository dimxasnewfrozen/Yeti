using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SDL3;

namespace Yeti.Backend.Sdl3;

/// <summary>
/// The SDL_gpu device over Vulkan (M20 G1, D-074; docs/design/sdl3-backend.md 2). Resources are created at once;
/// frame commands are recorded as compact structs with their native handles resolved, then replayed at
/// <see cref="EndFrame"/> into one command buffer: a leading copy pass with the transient ring and every in-frame
/// upload (legal because a region is written at most once per frame, before it is read: D-073), then the stream in
/// order (passes; mipmaps, copies and readbacks in place), the MSAA resolve and the flipped blit to the swapchain.
/// Load-time uploads (<c>Upload*</c>) are batched into their own command buffer, submitted at the next frame, past a
/// size threshold, or at <see cref="Dispose"/>.
/// </summary>
/// <remarks>
/// <para><b>Conventions:</b> GL's framebuffer layout (<see cref="GpuConventions.Sdl3"/>): the vertex wrapper negates
/// clip Y, pipelines invert the front face, and the window is drawn into a back buffer (RGBA8, or MSAA plus a resolve
/// texture) that is blitted to the swapchain flipped. So viewports, scissors, copy regions and memory rows mean what
/// they mean on GL, and pass straight through.</para>
/// <para><b>Binding:</b> textures bind to logical units 0..15 (<see cref="TextureUnits"/>); at each draw the stage's
/// sampler slots get the units its program reads (<see cref="Sdl3CompiledStage.SamplerUnits"/>). An unbound unit reads
/// a 1×1 (0,0,0,1) texture, as an unbound GL unit does. A stale texture handle binds white, with a warning (M19's
/// policy). Shader inputs no stream feeds read a constant buffer with pitch 0: white for <c>vertexColor</c> (raylib's
/// <c>DrawMesh</c> default, which the GL device's output matches), zeros for the <c>uvec4</c> bone indices, and
/// (0,0,0,1) for any other float input (GL's initial current attribute value).</para>
/// <para><b>Uniforms:</b> one block per program, shared by both stages: pushes merge into the program's CPU copy,
/// which is pushed (each stage up to the bytes it reads) at the next draw with that program, once per pass.</para>
/// <para><b>Compute (M22, D-076):</b> compute shaders are programs in the same pool (their uniforms push the same way); a
/// compute pass records its declared writes, and at each dispatch an SDL compute pass is (re)begun whose read-write
/// bindings are ordered as the bound shader declares them (a pass whose pipelines write different slots becomes several
/// SDL compute passes). Storage buffers and textures bind to logical slots (<see cref="StorageBinding"/>), mapped per
/// stage like texture units. Indirect draws pass their count to SDL.</para>
/// <para>Main thread only. No timestamp queries (<see cref="GpuCaps.TimestampQueries"/> false).</para>
/// </remarks>
internal sealed partial class Sdl3GpuDevice : IGpuDevice
{
    private const int MaxUnits = TextureUnits.Count;

    private readonly ISdlGpu _api;
    private readonly Sdl3WindowSurface? _window;
    private readonly bool _debug;
    private readonly Sdl3ShaderCompiler _compiler;
    private readonly int _loadBatchBytes;
    private readonly HandlePool<Sdl3BufferRecord> _buffers;
    private readonly HandlePool<Sdl3TextureRecord> _textures;
    private readonly HandlePool<Sdl3ProgramRecord> _shaders;
    private readonly PipelineCache<Sdl3PipelineRecord> _pipelines;
    private readonly HandlePool<Sdl3ComputePipelineRecord> _computePipelines;
    private readonly Dictionary<ComputePipelineDesc, GpuComputePipeline> _computeByDesc = [];
    private readonly Dictionary<SamplerDesc, GpuSampler> _samplerByDesc = [];
    private readonly List<nint> _samplerNatives = [0];
    private readonly SDL.GPUTextureFormat _depth24;
    private readonly Sdl3Recording _frame = new();
    private readonly Sdl3Recording _load = new();
    private readonly TransientRing _ring;
    private readonly List<GpuBuffer> _ringBuffers = [];
    private readonly List<int> _ringUsed = [];
    private readonly GpuTexture _black;
    private readonly nint _defaults;
    private readonly bool _instanceDefaults; // Metal: the defaults stream steps per instance (see DefaultsCapacity)
    private GpuBuffer _defaultsBuffer; // Metal: the defaults pattern once per instance, grown on demand
    private int _defaultsInstances;
    private readonly GpuShader[] _clearShaders = new GpuShader[5];
    private HashSet<uint>? _reportedStale;
    private nint _staging;
    private uint _stagingSize;
    private bool? _vsync;
    private bool _inFrame;
    private bool _swapchainAcquired; // this frame's command buffer holds a swapchain texture: it must be submitted, not cancelled
    private bool _windowResolved; // during replay: the MSAA back buffer's resolve texture holds everything drawn so far
    private bool _disposed;
    private nint _idleFence; // CollectIdle's last empty submission, until the GPU reaches it
    private readonly int _compressedSupport; // bit per TextureFormat: the block-compressed formats SDL can sample

    // The window's back buffer (design 2.8): colour (MSAA when asked), its resolve texture, and depth.
    private GpuTexture _backColor, _backResolve, _backDepth;
    private int _backWidth, _backHeight, _backSamples;

    /// <summary>Creates the device on <paramref name="api"/>; <paramref name="window"/> (null in tests) supplies vsync, MSAA and minimized state.</summary>
    internal Sdl3GpuDevice(ISdlGpu api, Sdl3WindowSurface? window, in DeviceOptions options)
    {
        _api = api;
        _window = window;
        _debug = options.Debug;
        _loadBatchBytes = Math.Max(1 << 20, options.LoadBatchBytes);
        var cacheDirectory = options.ShaderCacheDirectory switch
        {
            null => Sdl3ShaderCache.DefaultDirectory(options.AppName ?? "Yeti"),
            "" => null,
            var path => path,
        };
        // SPIR-V for Vulkan; MSL for Metal (M21 MO1), as the device says it takes.
        var target = (api.ShaderFormats & SDL.GPUShaderFormat.SPIRV) != 0 ? Sdl3ShaderTarget.Spirv
            : (api.ShaderFormats & SDL.GPUShaderFormat.MSL) != 0 ? Sdl3ShaderTarget.Msl
            : throw new InvalidOperationException($"The SDL3 GPU device ({api.DriverName}) takes neither SPIR-V nor MSL shaders.");
        _compiler = new Sdl3ShaderCompiler(new Sdl3ShaderCache(cacheDirectory), target);
        // Metal rejects a vertex buffer stride of 0 unless the step function is constant, which SDL 3.4 can't ask for
        // (SDL_gpu_metal.m copies the pitch into MTLVertexBufferLayoutDescriptor.stride, step rate 1). There the
        // defaults stream steps per instance over a buffer holding its pattern once per instance.
        _instanceDefaults = api.DriverName == "metal";
        _buffers = new HandlePool<Sdl3BufferRecord>(b => _api.ReleaseBuffer(b.Native));
        _textures = new HandlePool<Sdl3TextureRecord>(t => _api.ReleaseTexture(t.Native));
        _shaders = new HandlePool<Sdl3ProgramRecord>(p =>
        {
            if (p.Vertex != 0) _api.ReleaseShader(p.Vertex);
            if (p.Fragment != 0) _api.ReleaseShader(p.Fragment);
        });
        _pipelines = new PipelineCache<Sdl3PipelineRecord>(CreatePipelineRecord, ReleasePipelineRecord);
        _computePipelines = new HandlePool<Sdl3ComputePipelineRecord>(p => _api.ReleaseComputePipeline(p.Native));
        _ring = new TransientRing(Math.Max(1 << 16, options.TransientRingBytes));

        // SDL promises D24 or D32F for depth targets, not both: Depth24 maps to whichever exists. AMD's Vulkan lacks D24, and
        // so does Metal on Apple silicon (isDepth24Stencil8PixelFormatSupported is false there): both get D32F.
        const SDL.GPUTextureUsageFlags depthUsage = SDL.GPUTextureUsageFlags.DepthStencilTarget | SDL.GPUTextureUsageFlags.Sampler;
        _depth24 = api.SupportsFormat(SDL.GPUTextureFormat.D24Unorm, depthUsage) ? SDL.GPUTextureFormat.D24Unorm : SDL.GPUTextureFormat.D32Float;
        var maxMsaa = 1;
        foreach (var n in (ReadOnlySpan<int>)[2, 4, 8])
            if (api.SupportsSampleCount(SDL.GPUTextureFormat.R8G8B8A8Unorm, Sdl3Formats.Samples(n)) && api.SupportsSampleCount(_depth24, Sdl3Formats.Samples(n)))
                maxMsaa = n;
        // SDL 3.4 has no texture-size limit query (design 2.2, open item): 8192 is what every Vulkan desktop GPU allows.
        // Block-compressed formats (M21 CT1): asked once (Vulkan's textureCompressionBC covers all of them on desktop GPUs;
        // Metal answers supportsBCTextureCompression, true on Apple silicon with macOS 11+). Missing ones decode on the CPU.
        foreach (var format in (ReadOnlySpan<TextureFormat>)[TextureFormat.Bc1, TextureFormat.Bc4, TextureFormat.Bc5, TextureFormat.Bc7])
            if (api.SupportsFormat(Sdl3Formats.Texture(format, _depth24), SDL.GPUTextureUsageFlags.Sampler))
                _compressedSupport |= 1 << (int)format;
        // M22 (D-076): SDL_gpu has compute, storage buffers and textures, indirect draws and 3D textures on every driver.
        // M22 S8: 3D storage textures (volumetric fog) are asked for: Metal lacks 3D storage writes on some older GPUs.
        const SDL.GPUTextureUsageFlags computeStorage = SDL.GPUTextureUsageFlags.ComputeStorageRead | SDL.GPUTextureUsageFlags.ComputeStorageWrite;
        var storage3D = api.SupportsFormat(SDL.GPUTextureFormat.R16G16B16A16Float, computeStorage | SDL.GPUTextureUsageFlags.GraphicsStorageRead, SDL.GPUTextureType.TextureType3D)
            && api.SupportsFormat(SDL.GPUTextureFormat.R16G16B16A16Float, computeStorage | SDL.GPUTextureUsageFlags.Sampler, SDL.GPUTextureType.TextureType3D);
        Caps = new GpuCaps(MaxTextureSize: 8192, MaxMsaa: maxMsaa, TimestampQueries: false, SamplerObjects: true, FramesInFlight: 2, DebugGroups: true,
            Compute: true, StorageBuffers: true, IndirectDraws: true, Textures3D: true, StorageTextures3D: storage3D);
        Name = $"SDL3 {(api.DriverName == "metal" ? "Metal" : "Vulkan")} ({api.DeviceName})";

        White = CreateTexture(new TextureDesc(1, 1, TextureFormat.Rgba8, Name: "white"));
        UploadTexture(White, new TextureRegion(0, 0, 1, 1), [255, 255, 255, 255]);
        _black = CreateTexture(new TextureDesc(1, 1, TextureFormat.Rgba8, Name: "unbound unit"));
        UploadTexture(_black, new TextureRegion(0, 0, 1, 1), [0, 0, 0, 255]);
        var defaultsInfo = new SDL.GPUBufferCreateInfo { Usage = SDL.GPUBufferUsageFlags.Vertex, Size = DefaultsBytes };
        _defaults = Check(api.CreateBuffer(defaultsInfo, "vertex defaults"), "the vertex defaults buffer");
        ReadOnlySpan<float> defaults = [0, 0, 0, 1, 0, 0, 0, 0, 1, 1, 1, 1]; // float inputs (0,0,0,1); uvec4 inputs zeros; vertexColor white
        var record = _load.AddUpload(MemoryMarshal.AsBytes(defaults));
        _load.Add(new Sdl3Command { Op = Sdl3Op.UploadBuffer, Target = _defaults, I0 = 0, Data = record, Length = DefaultsBytes });
        if (_instanceDefaults) DefaultsFor(DefaultsInitialInstances);
    }

    /// <summary>The instances the Metal defaults buffer holds at first (grown to the next power of two on demand).</summary>
    internal const int DefaultsInitialInstances = 64;

    /// <summary>The instances the Metal defaults buffer holds now (0 on Vulkan, whose defaults stream has pitch 0).</summary>
    internal int DefaultsCapacity => _defaultsInstances;

    /// <summary>
    /// Metal: the defaults buffer's native handle, holding the pattern for at least <paramref name="instances"/> instances.
    /// A bigger buffer is created with its data hoisted into the frame's uploads (it has no readers yet, as with any
    /// buffer created mid-frame) and the old one is destroyed after the frames that read it.
    /// </summary>
    private nint DefaultsFor(int instances)
    {
        if (instances > _defaultsInstances)
        {
            var capacity = Math.Max(DefaultsInitialInstances, (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)Math.Max(1, instances)));
            var bytes = new byte[capacity * DefaultsBytes];
            ReadOnlySpan<float> pattern = [0, 0, 0, 1, 0, 0, 0, 0, 1, 1, 1, 1];
            for (var i = 0; i < capacity; i++) MemoryMarshal.AsBytes(pattern).CopyTo(bytes.AsSpan(i * DefaultsBytes));
            var old = _defaultsBuffer;
            _defaultsBuffer = CreateBuffer(new BufferDesc(bytes.Length, BufferUsage.Vertex, Name: "vertex defaults (per instance)"), bytes);
            if (!old.IsNull) Destroy(old);
            _defaultsInstances = capacity;
        }
        return _buffers.Get(_defaultsBuffer.Value).Native;
    }

    /// <summary>
    /// Creates the device for <paramref name="window"/> (already created): an SDL_gpu device that claims the window, on
    /// Vulkan, or on Metal on macOS (M21 MO1). Debug devices ask SDL for Vulkan's validation layers (used when installed).
    /// </summary>
    /// <exception cref="InvalidOperationException">The window doesn't exist yet, or SDL has no Vulkan (or Metal) device.</exception>
    public static Sdl3GpuDevice Create(Sdl3WindowSurface window, in DeviceOptions options)
    {
        if (window.Handle == 0) throw new InvalidOperationException("The SDL3 GPU device needs the window: create it first (IWindowSurface.Create).");
        return new Sdl3GpuDevice(SdlGpu.Create(window.Handle, options.Debug), window, options);
    }

    private const int DefaultsBytes = 48;

    /// <inheritdoc />
    public string Name { get; }

    /// <inheritdoc />
    public Action<string>? Warning { get; set; }

    /// <inheritdoc />
    public GpuCaps Caps { get; }

    /// <inheritdoc />
    public GpuConventions Conventions => GpuConventions.Sdl3;

    /// <inheritdoc />
    /// <remarks>Uncompressed formats always; block-compressed ones as <c>SDL_GPUTextureSupportsFormat</c> answered at creation.</remarks>
    public bool SupportsFormat(TextureFormat format) =>
        format != TextureFormat.None && (!format.IsBlockCompressed() || (_compressedSupport & (1 << (int)format)) != 0);

    /// <inheritdoc />
    public GpuTexture White { get; }

    /// <inheritdoc />
    /// <remarks>The back buffer's format, which pipelines target; the real swapchain (BGRA8) is touched only by the present blit.</remarks>
    public TextureFormat SwapchainFormat => TextureFormat.Rgba8;

    /// <inheritdoc />
    public long Frame { get; private set; }

    /// <inheritdoc />
    /// <remarks>Always empty: SDL_gpu 3.4 has no query API.</remarks>
    public ReadOnlySpan<GpuTimestamp> CompletedTimestamps => [];

    /// <inheritdoc />
    public ICommandList? FrameCommands => _inFrame ? this : null;

    /// <summary>The window back buffer's sample count (1 without MSAA), for tests.</summary>
    internal int BackBufferSamples => _backSamples;

    /// <summary>The MSAA samples the back buffer asks for when there is no window (tests); a window's own setting wins.</summary>
    internal int WindowlessMsaa { get; set; }

    /// <summary>The SDL texture behind a live handle, for tests.</summary>
    internal nint NativeOf(GpuTexture texture) => _textures.Get(texture.Value).Native;

    /// <summary>The SDL buffer behind a live handle, for tests.</summary>
    internal nint NativeOf(GpuBuffer buffer) => _buffers.Get(buffer.Value).Native;

    /// <summary>Pipelines created (distinct descriptions), for tests and stats.</summary>
    internal int PipelineCount => _pipelines.Count;

    // ------------------------------------------------------------------ resources

    /// <inheritdoc />
    public GpuBuffer CreateBuffer(in BufferDesc desc, ReadOnlySpan<byte> initial = default)
    {
        if (desc.Size <= 0) throw new ArgumentException("A buffer needs a positive size.", nameof(desc));
        if (initial.Length > desc.Size) throw new ArgumentException("More initial data than the buffer holds.", nameof(initial));
        var usage = SdlBufferUsage(desc.Usage);
        var info = new SDL.GPUBufferCreateInfo { Usage = usage, Size = (uint)desc.Size };
        var native = Check(_api.CreateBuffer(info, _debug ? desc.Name : null), $"buffer '{desc.Name}' ({desc.Size} bytes)");
        var buffer = new GpuBuffer(_buffers.Add(new Sdl3BufferRecord(native, desc)));
        if (!initial.IsEmpty)
        {
            // A new buffer has no readers yet, so even inside a pass its data can join the frame's hoisted uploads.
            if (_inFrame) RecordBufferUpload(_frame, buffer, 0, initial);
            else UploadBuffer(buffer, 0, initial);
        }
        return buffer;
    }

    /// <summary>
    /// SDL's usage flags for a buffer. Uniforms are pushed, not buffers (design 2.7), and a plain buffer is usable as
    /// vertices and indices. M22: a storage or indirect buffer gets only what it asks for, because SDL synchronizes a
    /// buffer written by a compute pass (or an upload) for one "default usage", the first of vertex, index, indirect,
    /// graphics storage read: a vertex flag it didn't ask for would leave its indirect or storage readers unsynchronized.
    /// </summary>
    internal static SDL.GPUBufferUsageFlags SdlBufferUsage(BufferUsage usage)
    {
        if ((usage & (BufferUsage.Storage | BufferUsage.Indirect)) == 0) return SDL.GPUBufferUsageFlags.Vertex | SDL.GPUBufferUsageFlags.Index;
        SDL.GPUBufferUsageFlags flags = 0;
        if ((usage & BufferUsage.Vertex) != 0) flags |= SDL.GPUBufferUsageFlags.Vertex;
        if ((usage & BufferUsage.Index) != 0) flags |= SDL.GPUBufferUsageFlags.Index;
        if ((usage & BufferUsage.Indirect) != 0) flags |= SDL.GPUBufferUsageFlags.Indirect;
        if ((usage & BufferUsage.Storage) != 0)
            flags |= SDL.GPUBufferUsageFlags.GraphicsStorageRead | SDL.GPUBufferUsageFlags.ComputeStorageRead | SDL.GPUBufferUsageFlags.ComputeStorageWrite;
        return flags;
    }

    /// <inheritdoc />
    public GpuTexture CreateTexture(in TextureDesc desc)
    {
        if (desc.Width <= 0 || desc.Height <= 0) throw new ArgumentException("A texture needs a positive size.", nameof(desc));
        if (desc.Width > Caps.MaxTextureSize || desc.Height > Caps.MaxTextureSize)
            throw new ArgumentException($"A {desc.Width}×{desc.Height} texture is larger than {Caps.MaxTextureSize} pixels on a side.", nameof(desc));
        if (TextureFormats.CompressedDescError(desc) is { } compressedError) throw new ArgumentException($"Texture '{desc.Name}': {compressedError}.", nameof(desc));
        if (!SupportsFormat(desc.Format)) throw new NotSupportedException($"Texture '{desc.Name}': this GPU doesn't support {desc.Format} (check SupportsFormat).");
        if (desc.Depth < 1 || desc.Depth > Caps.MaxTextureSize) throw new ArgumentException($"Texture '{desc.Name}': {desc.Depth} slices.", nameof(desc));
        if (desc.Is3D && ((desc.Usage & TextureUsage.RenderTarget) != 0 || desc.SampleCount > 1 || desc.Format.IsDepth() || desc.Format.IsBlockCompressed()))
            throw new ArgumentException($"Texture '{desc.Name}': a 3D texture is sampled or storage, uncompressed colour, 1 sample.", nameof(desc));
        var depth = desc.Format.IsDepth();
        var samples = Math.Max(1, desc.SampleCount);
        SDL.GPUTextureUsageFlags usage = 0;
        if ((desc.Usage & TextureUsage.Sampled) != 0 && samples == 1) usage |= SDL.GPUTextureUsageFlags.Sampler; // MSAA textures only resolve
        if ((desc.Usage & TextureUsage.RenderTarget) != 0) usage |= depth ? SDL.GPUTextureUsageFlags.DepthStencilTarget : SDL.GPUTextureUsageFlags.ColorTarget;
        // SDL_GenerateMipmapsForGPUTexture blits into the levels; compressed mips come from the file (and can't be targets).
        if (desc.MipLevels > 1 && !depth && !desc.Format.IsBlockCompressed()) usage |= SDL.GPUTextureUsageFlags.ColorTarget;
        var format = Sdl3Formats.Texture(desc.Format, _depth24);
        var type = desc.Is3D ? SDL.GPUTextureType.TextureType3D : SDL.GPUTextureType.TextureType2D;
        if ((desc.Usage & TextureUsage.Storage) != 0)
        {
            // SDL forbids SAMPLER with GRAPHICS_STORAGE_READ: a sampled storage texture is read through samplers in
            // graphics stages (imageLoad there needs a texture without Sampled usage).
            var storage = SDL.GPUTextureUsageFlags.ComputeStorageRead | SDL.GPUTextureUsageFlags.ComputeStorageWrite
                | ((usage & SDL.GPUTextureUsageFlags.Sampler) == 0 ? SDL.GPUTextureUsageFlags.GraphicsStorageRead : 0);
            if (samples > 1 || depth || desc.Format.IsBlockCompressed() || !_api.SupportsFormat(format, storage, type))
                throw new NotSupportedException($"Texture '{desc.Name}': this GPU can't use a {desc.Format} {(desc.Is3D ? "3D" : "2D")} texture as storage.");
            usage |= storage;
        }
        if (usage == 0) usage = SDL.GPUTextureUsageFlags.Sampler;
        var info = new SDL.GPUTextureCreateInfo
        {
            Type = type,
            Format = format,
            Usage = usage,
            Width = (uint)desc.Width,
            Height = (uint)desc.Height,
            LayerCountOrDepth = (uint)desc.Depth,
            NumLevels = (uint)Math.Max(1, desc.MipLevels),
            SampleCount = Sdl3Formats.Samples(samples),
        };
        var created = ProfileNow();
        var native = Check(_api.CreateTexture(info, _debug ? desc.Name : null), $"texture '{desc.Name}' ({desc.Width}×{desc.Height} {desc.Format})");
        ProfileCreated(created);
        return new GpuTexture(_textures.Add(new Sdl3TextureRecord(native, desc, format) { Sampler = DefaultSampler(desc) }));
    }

    /// <summary>The sampling a new texture starts with: raylib's default (nearest, repeat; nearest mip with mipmaps), depth clamped (as on GL).</summary>
    internal static SamplerDesc DefaultSampler(in TextureDesc desc)
    {
        var wrap = desc.Format.IsDepth() ? WrapMode.Clamp : WrapMode.Repeat;
        return new SamplerDesc(Filter.Nearest, Filter.Nearest, desc.MipLevels > 1 ? MipFilter.Nearest : MipFilter.None, wrap, wrap);
    }

    /// <inheritdoc />
    public GpuSampler GetSampler(in SamplerDesc desc)
    {
        if (_samplerByDesc.TryGetValue(desc, out var sampler)) return sampler;
        var info = Sdl3Formats.Sampler(desc);
        var native = Check(_api.CreateSampler(info), "sampler " + desc);
        sampler = new GpuSampler((uint)_samplerNatives.Count);
        _samplerNatives.Add(native);
        _samplerByDesc.Add(desc, sampler);
        return sampler;
    }

    /// <inheritdoc />
    /// <remarks>
    /// The SDL3 toolchain (<see cref="Sdl3ShaderCompiler"/>): the embedded seed, then the per-user disk cache
    /// (<see cref="DeviceOptions.ShaderCacheDirectory"/>), then glslang; then one <c>SDL_GPUShader</c> per stage. A
    /// disk-cache entry SDL rejects is deleted and the program compiled again, once.
    /// </remarks>
    public ShaderResult CreateShader(in ShaderDesc desc)
    {
        var created = ProfileNow();
        var result = _compiler.Compile(desc);
        ProfileCreated(created);
        if (!result.Ok) return new ShaderResult(default, null, result.Log);
        if (!CreateStages(result.Program!, out var vertex, out var fragment, out var error) && result.Origin == Sdl3ShaderOrigin.Disk)
        {
            Warning?.Invoke($"{desc.Name ?? "shader"}: SDL3 rejected the shader cache's copy ({error}); compiling it again.");
            result = _compiler.Recompile(desc);
            if (!result.Ok) return new ShaderResult(default, null, result.Log);
            CreateStages(result.Program!, out vertex, out fragment, out error);
        }
        if (vertex == 0) return new ShaderResult(default, null, $"{desc.Name ?? "shader"}: SDL3 rejected the compiled {(result.Program!.Target == Sdl3ShaderTarget.Msl ? "MSL" : "SPIR-V")}: {error}");
        var program = result.Program!;
        var record = new Sdl3ProgramRecord(vertex, fragment, program);
        var handle = new GpuShader(_shaders.Add(record));
        return new ShaderResult(handle, program.Reflection, "");
    }

    /// <summary>Both stages' <c>SDL_GPUShader</c>s; false (none kept, <paramref name="error"/> set) if SDL rejects either.</summary>
    private bool CreateStages(Sdl3CompiledProgram program, out nint vertex, out nint fragment, out string error)
    {
        error = "";
        var format = program.Target == Sdl3ShaderTarget.Msl ? SDL.GPUShaderFormat.MSL : SDL.GPUShaderFormat.SPIRV;
        vertex = CreateStage(program.Vertex, SDL.GPUShaderStage.Vertex, format);
        fragment = vertex == 0 ? 0 : CreateStage(program.Fragment, SDL.GPUShaderStage.Fragment, format);
        if (vertex != 0 && fragment != 0) return true;
        error = _api.LastError;
        if (vertex != 0) _api.ReleaseShader(vertex);
        vertex = fragment = 0;
        return false;
    }

    private nint CreateStage(Sdl3CompiledStage stage, SDL.GPUShaderStage kind, SDL.GPUShaderFormat format)
    {
        var info = new SDL.GPUShaderCreateInfo
        {
            CodeSize = (nuint)stage.Code.Length,
            Format = format,
            Stage = kind,
            NumSamplers = (uint)stage.NumSamplers,
            NumStorageTextures = (uint)stage.StorageTextureSlots.Length,
            NumStorageBuffers = (uint)stage.StorageBufferSlots.Length,
            // The clear program pushes its colour to fragment slot 0 like any program; no stage uses more than one block.
            NumUniformBuffers = (uint)stage.NumUniformBuffers,
        };
        return _api.CreateShader(info, stage.Code, stage.EntryPoint);
    }

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    public GpuPipeline GetPipeline(in PipelineDesc desc)
    {
        if (!_shaders.TryGet(desc.Shader.Value, out var program)) throw new ArgumentException("The pipeline's shader is not a live handle.", nameof(desc));
        if (program.Compute != null) throw new ArgumentException("GetPipeline with a compute shader: use GetComputePipeline.", nameof(desc));
        return _pipelines.Get(desc);
    }

    /// <inheritdoc />
    /// <remarks>
    /// The toolchain's compute path (<see cref="Sdl3ShaderCompiler.CompileCompute"/>: the disk cache, then glslang); the
    /// SDL pipeline itself is created by <see cref="GetComputePipeline"/> (SDL_gpu compiles compute code with the pipeline).
    /// </remarks>
    public ShaderResult CreateComputeShader(in ComputeShaderDesc desc)
    {
        var created = ProfileNow();
        var result = _compiler.CompileCompute(desc);
        ProfileCreated(created);
        if (!result.Ok) return new ShaderResult(default, null, result.Log);
        var handle = new GpuShader(_shaders.Add(new Sdl3ProgramRecord(result.Shader!, desc)));
        return new ShaderResult(handle, result.Shader!.Reflection, "");
    }

    /// <inheritdoc />
    /// <remarks><c>SDL_CreateGPUComputePipeline</c> on first use. If SDL rejects it, its disk-cache entry is deleted and this throws.</remarks>
    public GpuComputePipeline GetComputePipeline(in ComputePipelineDesc desc)
    {
        if (_computeByDesc.TryGetValue(desc, out var existing)) return existing;
        if (!_shaders.TryGet(desc.Shader.Value, out var program) || program.Compute == null)
            throw new ArgumentException("The compute pipeline's shader is not a live compute shader.", nameof(desc));
        var created = ProfileNow();
        var native = CreateComputeNative(program.Compute);
        if (native == 0)
        {
            // A damaged disk-cache entry must not stick: the next run compiles it again.
            var error = _api.LastError;
            _compiler.Cache?.Remove(Sdl3ShaderCache.ComputeKey(program.ComputeDesc, _compiler.Target));
            throw new InvalidOperationException($"SDL3 could not create the compute pipeline '{program.ComputeDesc.Name}': {error}");
        }
        ProfileCreated(created);
        var handle = new GpuComputePipeline(_computePipelines.Add(new Sdl3ComputePipelineRecord(desc, program, native)));
        _computeByDesc.Add(desc, handle);
        return handle;
    }

    private nint CreateComputeNative(Sdl3CompiledCompute compute)
    {
        var (x, y, z) = compute.Reflection.WorkgroupSize;
        var info = new SDL.GPUComputePipelineCreateInfo
        {
            Format = compute.Target == Sdl3ShaderTarget.Msl ? SDL.GPUShaderFormat.MSL : SDL.GPUShaderFormat.SPIRV,
            NumSamplers = (uint)compute.SamplerUnits.Length,
            NumReadonlyStorageTextures = (uint)compute.ReadOnlyTextures.Length,
            NumReadonlyStorageBuffers = (uint)compute.ReadOnlyBuffers.Length,
            NumReadwriteStorageTextures = (uint)compute.ReadWriteTextures.Length,
            NumReadwriteStorageBuffers = (uint)compute.ReadWriteBuffers.Length,
            NumUniformBuffers = (uint)compute.NumUniformBuffers,
            ThreadcountX = (uint)x,
            ThreadcountY = (uint)y,
            ThreadcountZ = (uint)z,
        };
        return _api.CreateComputePipeline(info, compute.Code, compute.EntryPoint);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Submits pending load-time uploads, then downloads the range in its own command buffer and waits for its fence
    /// (which also waits for every frame submitted before it).
    /// </remarks>
    public unsafe byte[] ReadBufferForTests(GpuBuffer buffer, int offset, int size)
    {
        if (_inFrame) throw new InvalidOperationException("ReadBufferForTests inside a frame.");
        var b = _buffers.Get(buffer.Value);
        if (offset < 0 || size <= 0 || offset + size > b.Desc.Size)
            throw new ArgumentOutOfRangeException(nameof(size), $"Bytes {offset}..{offset + size} of the {b.Desc.Size}-byte buffer '{b.Desc.Name}'.");
        FlushLoads();
        var transfer = Check(_api.CreateTransferBuffer(SDL.GPUTransferBufferUsage.Download, (uint)size), "a buffer readback");
        try
        {
            var cmd = _api.AcquireCommandBuffer();
            var copy = _api.BeginCopyPass(cmd);
            _api.DownloadFromBuffer(copy, new SDL.GPUBufferRegion { Buffer = b.Native, Offset = (uint)offset, Size = (uint)size },
                new SDL.GPUTransferBufferLocation { TransferBuffer = transfer });
            _api.EndCopyPass(copy);
            var fence = _api.SubmitAndAcquireFence(cmd);
            if (fence != 0)
            {
                _api.WaitForFence(fence);
                _api.ReleaseFence(fence);
            }
            else _api.WaitForIdle();
            var address = _api.Map(transfer, false);
            if (address == 0) throw new InvalidOperationException("SDL3 could not map a buffer readback: " + _api.LastError);
            var bytes = new ReadOnlySpan<byte>((void*)address, size).ToArray();
            _api.Unmap(transfer);
            return bytes;
        }
        finally
        {
            _api.ReleaseTransferBuffer(transfer);
        }
    }

    /// <summary>
    /// Creates the pipelines for <paramref name="descs"/> now (and their variant for the window's MSAA count when they
    /// target the window), so the first frames that use them don't pay the creation cost (about 70 ms cold each; the
    /// driver's disk cache makes later runs fast). Optional.
    /// </summary>
    internal void WarmUp(IEnumerable<PipelineDesc> descs)
    {
        foreach (var desc in descs)
        {
            if (!_shaders.IsValid(desc.Shader.Value)) continue;
            var record = _pipelines.Get(_pipelines.Get(desc)).Item;
            if (_backSamples > 1 && desc.Targets == WindowTargets) PipelineNative(record, _backSamples);
        }
    }

    private static readonly TargetFormats WindowTargets = new(TextureFormat.Rgba8, Depth: TextureFormat.Depth24);

    /// <inheritdoc />
    public TextureDesc Describe(GpuTexture texture) => _textures.Get(texture.Value).Desc;

    /// <inheritdoc />
    public ShaderReflection Reflect(GpuShader shader) => _shaders.Get(shader.Value).Reflection;

    /// <inheritdoc />
    /// <remarks>State, not an upload: the sampler is picked when the texture is bound with a default sampler.</remarks>
    public void SetTextureSampler(GpuTexture texture, in SamplerDesc sampler) => _textures.Get(texture.Value).Sampler = sampler;

    /// <inheritdoc />
    public SamplerDesc TextureSampler(GpuTexture texture) => _textures.Get(texture.Value).Sampler;

    /// <inheritdoc />
    /// <remarks>Batched into the pending load command buffer (submitted before the next frame's, or past the size threshold).</remarks>
    public void UploadBuffer(GpuBuffer buffer, int offset, ReadOnlySpan<byte> data) => RecordBufferUpload(_load, buffer, offset, data);

    /// <inheritdoc />
    public void UploadTexture(GpuTexture texture, in TextureRegion region, ReadOnlySpan<byte> pixels) => RecordTextureUpload(_load, texture, region, pixels);

    /// <inheritdoc />
    public void UploadMipmaps(GpuTexture texture) =>
        _load.Add(new Sdl3Command { Op = Sdl3Op.Mipmaps, Target = MipmapTarget(texture) });

    /// <inheritdoc />
    public void UploadCopy(in TextureCopy copy) => _load.Add(CopyCommand(copy));

    /// <inheritdoc />
    public void Destroy(GpuBuffer buffer) => _buffers.Destroy(buffer.Value, Frame);

    /// <inheritdoc />
    public void Destroy(GpuTexture texture)
    {
        if (texture == White || texture == _black) return;
        _textures.Destroy(texture.Value, Frame);
    }

    /// <inheritdoc />
    public void Destroy(GpuShader shader)
    {
        if (!_shaders.Destroy(shader.Value, Frame)) return;
        _pipelines.RemoveShader(shader, Frame);
        if (_computeByDesc.Remove(new ComputePipelineDesc(shader), out var compute)) _computePipelines.Destroy(compute.Value, Frame);
    }

    private void RecordBufferUpload(Sdl3Recording into, GpuBuffer buffer, int offset, ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return;
        var b = _buffers.Get(buffer.Value);
        if (offset < 0 || offset + data.Length > b.Desc.Size)
            throw new ArgumentOutOfRangeException(nameof(offset), $"Writing {data.Length} bytes at {offset} overruns the {b.Desc.Size}-byte buffer.");
        var at = into.AddUpload(data);
        // Cycling (a fresh backing buffer, no wait on frames in flight) only when the whole buffer is replaced.
        into.Add(new Sdl3Command { Op = Sdl3Op.UploadBuffer, Target = b.Native, I0 = offset, Data = at, Length = data.Length, Cycle = offset == 0 && data.Length == b.Desc.Size });
        if (ReferenceEquals(into, _load)) LoadGrew();
    }

    private void RecordTextureUpload(Sdl3Recording into, GpuTexture texture, in TextureRegion region, ReadOnlySpan<byte> pixels)
    {
        var t = _textures.Get(texture.Value);
        var blocks = t.Desc.Format.IsBlockCompressed();
        if (blocks && TextureFormats.CompressedRegionError(t.Desc, region) is { } error) throw new ArgumentException($"UpdateTexture '{t.Desc.Name}': {error}.", nameof(region));
        var slices = Math.Max(1, region.Depth);
        var bytes = blocks ? (int)t.Desc.Format.RegionBytes(region.Width, region.Height) : region.Width * region.Height * slices * Sdl3Formats.BytesPerPixel(t.Format);
        if (region.Width <= 0 || region.Height <= 0) return;
        var levelDepth = Math.Max(1, t.Desc.Depth >> region.MipLevel);
        if (region.Z < 0 || region.Z + slices > levelDepth) throw new ArgumentOutOfRangeException(nameof(region), $"Slices {region.Z}..{region.Z + slices} of a {levelDepth}-slice level.");
        if (pixels.Length < bytes) throw new ArgumentException($"{pixels.Length} bytes for a {region.Width}×{region.Height} {t.Desc.Format} region ({bytes} needed).", nameof(pixels));
        var levelWidth = Math.Max(1, t.Desc.Width >> region.MipLevel);
        var levelHeight = Math.Max(1, t.Desc.Height >> region.MipLevel);
        if (region.X < 0 || region.Y < 0 || region.X + region.Width > levelWidth || region.Y + region.Height > levelHeight)
            throw new ArgumentOutOfRangeException(nameof(region), $"{region} is outside the {levelWidth}×{levelHeight} level.");
        var at = into.AddUpload(pixels[..bytes]);
        var whole = region.X == 0 && region.Y == 0 && region.Width == levelWidth && region.Height == levelHeight && t.Desc.MipLevels <= 1
            && region.Z == 0 && slices == levelDepth;
        into.Add(new Sdl3Command
        {
            Op = Sdl3Op.UploadTexture, Target = t.Native, I0 = region.X, I1 = region.Y, I2 = region.Width, I3 = region.Height, Data = at, Length = bytes,
            I4 = region.MipLevel, Cycle = whole, Blocks = blocks, Z = region.Z, Depth = slices,
        });
        if (ReferenceEquals(into, _load)) LoadGrew();
    }

    private nint MipmapTarget(GpuTexture texture)
    {
        var t = _textures.Get(texture.Value);
        if (t.Desc.Format.IsBlockCompressed()) throw new InvalidOperationException($"GenerateMipmaps on '{t.Desc.Name}', a {t.Desc.Format} texture: its mips come from the file.");
        return t.Desc.MipLevels > 1 && !t.Desc.Format.IsDepth() ? t.Native : 0;
    }

    private Sdl3Command CopyCommand(in TextureCopy copy)
    {
        var source = _textures.Get(copy.Source.Value);
        var destination = _textures.Get(copy.Destination.Value);
        if (source.Desc.Is3D || destination.Desc.Is3D) throw new ArgumentException("CopyTexture with a 3D texture: not supported.", nameof(copy));
        if (source.Desc.Format.IsBlockCompressed() || destination.Desc.Format.IsBlockCompressed())
            throw new ArgumentException("CopyTexture with a block-compressed texture: compressed textures are sampled only (as on GL).", nameof(copy));
        if (source.Format != destination.Format)
            throw new ArgumentException($"CopyTexture between {source.Desc.Format} and {destination.Desc.Format}: the formats must match.", nameof(copy));
        if (source.Desc.SampleCount != destination.Desc.SampleCount)
            throw new ArgumentException($"CopyTexture from a {source.Desc.SampleCount}-sample to a {destination.Desc.SampleCount}-sample texture: SDL3 copies "
                + "can't resolve multisampling; resolve in the render pass instead (ColorAttachment with StoreOp.Resolve and a resolve texture).", nameof(copy));
        var r = copy.Region;
        return new Sdl3Command { Op = Sdl3Op.Copy, Source = source.Native, Target = destination.Native, I0 = r.X, I1 = r.Y, I2 = r.Width, I3 = r.Height };
    }

    /// <summary>Submits the load batch when it passes <see cref="DeviceOptions.LoadBatchBytes"/>.</summary>
    private void LoadGrew()
    {
        if (_load.UploadBytes >= _loadBatchBytes) FlushLoads();
    }

    // ------------------------------------------------------------------ frames

    /// <inheritdoc />
    /// <remarks>
    /// Null when minimized. Otherwise it submits pending load-time uploads, applies vsync, (re)creates the back buffer
    /// for the window's pixel size and MSAA, and starts recording; nothing reaches SDL until <see cref="EndFrame"/>.
    /// </remarks>
    public ICommandList? BeginFrame(int width, int height)
    {
        if (_inFrame) throw new InvalidOperationException("BeginFrame twice without EndFrame.");
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (width <= 0 || height <= 0 || _window?.Minimized == true) return null;
        ReleaseIdleFence();
        FlushLoads();
        if (_window != null && _vsync != _window.VSync)
        {
            _vsync = _window.VSync;
            _api.SetPresentMode(_window.VSync);
        }
        EnsureBackBuffer(width, height);
        BeginRecording();
        _inFrame = true;
        ProfileFrameBegun();
        return this;
    }

    private void EnsureBackBuffer(int width, int height)
    {
        var wanted = Math.Max(1, _window?.MsaaSamples ?? WindowlessMsaa);
        var samples = 1;
        while (samples * 2 <= Math.Min(wanted, Caps.MaxMsaa)) samples *= 2;
        if (width == _backWidth && height == _backHeight && samples == _backSamples) return;
        if (!_backColor.IsNull) Destroy(_backColor);
        if (!_backResolve.IsNull) Destroy(_backResolve);
        if (!_backDepth.IsNull) Destroy(_backDepth);
        var usage = TextureUsage.Sampled | TextureUsage.RenderTarget;
        _backColor = CreateTexture(new TextureDesc(width, height, TextureFormat.Rgba8, usage, SampleCount: samples, Name: "back buffer"));
        _backResolve = samples > 1 ? CreateTexture(new TextureDesc(width, height, TextureFormat.Rgba8, usage, Name: "back buffer resolve")) : default;
        _backDepth = CreateTexture(new TextureDesc(width, height, TextureFormat.Depth24, TextureUsage.RenderTarget, SampleCount: samples, Name: "back buffer depth"));
        (_backWidth, _backHeight, _backSamples) = (width, height, samples);
    }

    /// <summary>The 1-sample texture holding the window's image (the resolve texture with MSAA).</summary>
    private nint WindowImage => _textures.Get((_backSamples > 1 ? _backResolve : _backColor).Value).Native;

    /// <inheritdoc />
    /// <remarks>Waits for the GPU, releases everything, then releases the window from the device and destroys it.</remarks>
    public void Dispose()
    {
        if (_disposed) return;
        try
        {
            FlushLoads();
            _api.WaitForIdle();
            ReleaseIdleFence();
        }
        finally
        {
            _pipelines.Clear();
            _computePipelines.Clear();
            _computeByDesc.Clear();
            _shaders.Clear();
            _textures.Clear();
            _buffers.Clear();
            _ringBuffers.Clear(); // released with the buffer pool
            for (var i = 1; i < _samplerNatives.Count; i++) _api.ReleaseSampler(_samplerNatives[i]);
            _samplerNatives.RemoveRange(1, _samplerNatives.Count - 1);
            _samplerByDesc.Clear();
            if (_staging != 0) _api.ReleaseTransferBuffer(_staging);
            _staging = 0;
            if (_defaults != 0) _api.ReleaseBuffer(_defaults);
            _api.Dispose();
            _disposed = true;
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// SDL3 (M21, D-075): with no frames being submitted, SDL never runs the cleanup that really frees released objects,
    /// so this does it while minimized, without waiting:
    /// <list type="number">
    /// <item>If the previous idle submission hasn't completed (<c>SDL_QueryGPUFence</c>), nothing happens: earlier work
    /// may still use what was destroyed, and one empty submission at a time is enough.</item>
    /// <item>Otherwise, when objects are waiting, pending load-time uploads are submitted first (they may name them),
    /// the objects are released to SDL (which defers each until the command buffers using it complete), and an empty
    /// command buffer is submitted with a fence, which makes SDL free what earlier submissions no longer use.</item>
    /// </list>
    /// It never throws: if SDL can't submit the loads or hand out a command buffer, nothing is collected this time.
    /// </remarks>
    public void CollectIdle()
    {
        if (_inFrame) throw new InvalidOperationException("CollectIdle inside a frame.");
        if (_disposed) return;
        if (_idleFence != 0)
        {
            if (!_api.QueryFence(_idleFence)) return;
            ReleaseIdleFence();
        }
        if (_buffers.PendingCount + _textures.PendingCount + _shaders.PendingCount + _pipelines.PendingCount + _computePipelines.PendingCount == 0) return;
        // Never throws out of the minimized loop: a failing device skips the collect (objects wait for the next frame).
        if (!_load.IsEmpty)
        {
            try
            {
                FlushLoads(); // reports the dropped uploads through Warning itself
            }
            catch (Exception e) when (e is InvalidOperationException or ArgumentException)
            {
                return;
            }
        }
        var cmd = _api.TryAcquireCommandBuffer();
        if (cmd == 0) return;
        _buffers.Collect(Frame);
        _textures.Collect(Frame);
        _shaders.Collect(Frame);
        _pipelines.Collect(Frame);
        _computePipelines.Collect(Frame);
        _idleFence = _api.SubmitAndAcquireFence(cmd);
    }

    private void ReleaseIdleFence()
    {
        if (_idleFence == 0) return;
        _api.ReleaseFence(_idleFence);
        _idleFence = 0;
    }

    /// <summary>The texture to sample for <paramref name="texture"/>: white for a stale handle (M19), reported once per handle.</summary>
    private Sdl3TextureRecord SampledTexture(GpuTexture texture)
    {
        if (_textures.TryGet(texture.Value, out var t)) return t;
        if ((_reportedStale ??= []).Add(texture.Value))
            Warning?.Invoke($"A destroyed or stale texture handle (0x{texture.Value:X8}) was bound; white is drawn instead.");
        return _textures.Get(TextureBindingPolicy.Resolve(texture, live: false, White).Value);
    }

    private nint Check(nint native, string what) =>
        native != 0 ? native : throw new InvalidOperationException($"SDL3 could not create {what}: {_api.LastError}");
}

/// <summary>A device buffer: its SDL buffer and description.</summary>
internal sealed record Sdl3BufferRecord(nint Native, BufferDesc Desc);

/// <summary>A device texture: its SDL texture, description, actual SDL format and default-sampler state.</summary>
internal sealed record Sdl3TextureRecord(nint Native, TextureDesc Desc, SDL.GPUTextureFormat Format)
{
    /// <summary>The sampling used when it is bound with a default sampler.</summary>
    public SamplerDesc Sampler { get; set; }
}

/// <summary>
/// A device program: both SDL shaders and the compiled program, or (M22) a compute shader; and the CPU copy of its
/// uniform block.
/// </summary>
internal sealed class Sdl3ProgramRecord
{
    /// <summary>A graphics program.</summary>
    public Sdl3ProgramRecord(nint vertex, nint fragment, Sdl3CompiledProgram program)
    {
        Vertex = vertex;
        Fragment = fragment;
        Program = program;
        Reflection = program.Reflection;
        Shadow = new byte[Math.Max(16, Reflection.BlockSize)];
    }

    /// <summary>A compute shader (its SDL pipeline belongs to the compute pipeline record).</summary>
    public Sdl3ProgramRecord(Sdl3CompiledCompute compute, in ComputeShaderDesc desc)
    {
        Program = null!;
        Compute = compute;
        ComputeDesc = desc;
        Reflection = compute.Reflection;
        Shadow = new byte[Math.Max(16, Reflection.BlockSize)];
    }

    /// <summary>The vertex <c>SDL_GPUShader</c> (0 for compute).</summary>
    public nint Vertex { get; }

    /// <summary>The fragment <c>SDL_GPUShader</c> (0 for compute).</summary>
    public nint Fragment { get; }

    /// <summary>The compiled program (slots, uniform byte counts, reflection); null for a compute shader.</summary>
    public Sdl3CompiledProgram Program { get; }

    /// <summary>The compiled compute shader, or null for a graphics program.</summary>
    public Sdl3CompiledCompute? Compute { get; }

    /// <summary>The compute shader's description (for recompiling a rejected cache entry).</summary>
    public ComputeShaderDesc ComputeDesc { get; }

    /// <summary>The reflection of either kind.</summary>
    public ShaderReflection Reflection { get; }

    /// <summary>The block as pushed so far (pushes merge set members in).</summary>
    public byte[] Shadow { get; }

    /// <summary>Whether <see cref="Shadow"/> changed since it was last pushed to SDL.</summary>
    public bool Dirty { get; set; } = true;
}

/// <summary>A pipeline: its description and program, and the SDL pipeline per sample count (1, 2, 4, 8), created on demand.</summary>
internal sealed class Sdl3PipelineRecord(PipelineDesc desc, Sdl3ProgramRecord program)
{
    /// <summary>The description.</summary>
    public PipelineDesc Desc { get; } = desc;

    /// <summary>The program.</summary>
    public Sdl3ProgramRecord Program { get; } = program;

    /// <summary>SDL pipelines by <see cref="Sdl3Formats.SampleIndex"/>: the window's MSAA count may differ from the description's.</summary>
    public nint[] Natives { get; } = new nint[4];

    /// <summary>The vertex slot of the constant defaults stream, or -1 when every shader input has a stream.</summary>
    public int DefaultsSlot { get; set; } = -1;
}

/// <summary>A compute pipeline (M22): its description, compute shader record and SDL pipeline.</summary>
internal sealed record Sdl3ComputePipelineRecord(ComputePipelineDesc Desc, Sdl3ProgramRecord Program, nint Native);

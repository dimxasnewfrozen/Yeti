using SDL3;

namespace Yeti.Backend.Sdl3;

/// <summary>What a recorded command does (docs/design/sdl3-backend.md 2.3).</summary>
internal enum Sdl3Op : byte
{
    /// <summary>Upload <c>Data</c>/<c>Length</c> of the upload arena into buffer <c>Target</c> at <c>I0</c>.</summary>
    UploadBuffer,

    /// <summary>Upload <c>Data</c>/<c>Length</c> into texture <c>Target</c>: region <c>I0..I3</c> (x, y, w, h), mip <c>I4</c>.</summary>
    UploadTexture,

    /// <summary><c>SDL_GenerateMipmapsForGPUTexture</c> on <c>Target</c>.</summary>
    Mipmaps,

    /// <summary>Copy <c>Source</c> → <c>Target</c>, region <c>I0..I3</c>.</summary>
    Copy,

    /// <summary>Readback <c>I0</c> (an index into <see cref="Sdl3Recording.Readbacks"/>).</summary>
    Readback,

    /// <summary>Begin pass <c>I0</c> (an index into <see cref="Sdl3Recording.Passes"/>).</summary>
    BeginPass,

    /// <summary>End the open pass.</summary>
    EndPass,

    /// <summary>Viewport <c>I0..I3</c>, depth range <c>F0..F1</c>.</summary>
    Viewport,

    /// <summary>Scissor <c>I0..I3</c>.</summary>
    Scissor,

    /// <summary>Bind pipeline <c>Target</c>.</summary>
    BindPipeline,

    /// <summary>Bind buffer <c>Target</c> at offset <c>I1</c> to vertex slot <c>I0</c>.</summary>
    BindVertex,

    /// <summary>Bind index buffer <c>Target</c> at offset <c>I0</c>, 32-bit when <c>I1</c> is 1.</summary>
    BindIndex,

    /// <summary>Bind <c>Length</c> vertex-stage samplers from <c>Data</c> in <see cref="Sdl3Recording.Samplers"/>.</summary>
    VertexSamplers,

    /// <summary>Bind <c>Length</c> fragment-stage samplers from <c>Data</c> in <see cref="Sdl3Recording.Samplers"/>.</summary>
    FragmentSamplers,

    /// <summary>
    /// Push uniforms from <c>Data</c> in the uniform arena: <c>I0</c> bytes to vertex slot 0, <c>I1</c> bytes to fragment
    /// slot <c>I2</c>.
    /// </summary>
    PushUniforms,

    /// <summary><c>I0</c> vertices, <c>I1</c> instances, from vertex <c>I2</c>.</summary>
    Draw,

    /// <summary><c>I0</c> indices, <c>I1</c> instances, from index <c>I2</c>, vertex offset <c>I3</c>.</summary>
    DrawIndexed,

    /// <summary>Push debug group <see cref="Sdl3Recording.Strings"/>[<c>I0</c>].</summary>
    PushGroup,

    /// <summary>Pop the last debug group.</summary>
    PopGroup,

    /// <summary>
    /// M22: begin an SDL compute pass with <c>Length</c> read-write textures from <c>Data</c> in
    /// <see cref="Sdl3Recording.TextureWrites"/> and <c>I1</c> read-write buffers from <c>I0</c> in <see cref="Sdl3Recording.BufferWrites"/>.
    /// </summary>
    BeginCompute,

    /// <summary>End the open compute pass.</summary>
    EndCompute,

    /// <summary>Bind compute pipeline <c>Target</c>.</summary>
    BindComputePipeline,

    /// <summary>Bind <c>Length</c> compute samplers from <c>Data</c> in <see cref="Sdl3Recording.Samplers"/>.</summary>
    ComputeSamplers,

    /// <summary>Bind <c>Length</c> read-only compute storage textures from <c>Data</c> in <see cref="Sdl3Recording.Natives"/>.</summary>
    ComputeStorageTextures,

    /// <summary>Bind <c>Length</c> read-only compute storage buffers from <c>Data</c> in <see cref="Sdl3Recording.Natives"/>.</summary>
    ComputeStorageBuffers,

    /// <summary>Bind <c>Length</c> vertex-stage storage textures from <c>Data</c> in <see cref="Sdl3Recording.Natives"/>.</summary>
    VertexStorageTextures,

    /// <summary>Bind <c>Length</c> vertex-stage storage buffers from <c>Data</c> in <see cref="Sdl3Recording.Natives"/>.</summary>
    VertexStorageBuffers,

    /// <summary>Bind <c>Length</c> fragment-stage storage textures from <c>Data</c> in <see cref="Sdl3Recording.Natives"/>.</summary>
    FragmentStorageTextures,

    /// <summary>Bind <c>Length</c> fragment-stage storage buffers from <c>Data</c> in <see cref="Sdl3Recording.Natives"/>.</summary>
    FragmentStorageBuffers,

    /// <summary>Push <c>I0</c> compute uniform bytes from <c>Data</c> in the uniform arena to slot 0.</summary>
    PushComputeUniforms,

    /// <summary>Dispatch <c>I0</c>×<c>I1</c>×<c>I2</c> workgroups.</summary>
    Dispatch,

    /// <summary>Dispatch with the arguments in buffer <c>Target</c> at offset <c>I0</c>.</summary>
    DispatchIndirect,

    /// <summary><c>I1</c> indirect draws from buffer <c>Target</c> at offset <c>I0</c>.</summary>
    DrawIndirect,

    /// <summary><c>I1</c> indexed indirect draws from buffer <c>Target</c> at offset <c>I0</c>.</summary>
    DrawIndexedIndirect,
}

/// <summary>One recorded command: native handles resolved when it was recorded, plus a few numbers (see <see cref="Sdl3Op"/>).</summary>
internal struct Sdl3Command
{
    /// <summary>What it does.</summary>
    public Sdl3Op Op;

    /// <summary>The native object acted on.</summary>
    public nint Target;

    /// <summary>A second native object (a copy's source).</summary>
    public nint Source;

    /// <summary>Numbers whose meaning depends on <see cref="Op"/>.</summary>
    public int I0, I1, I2, I3, I4;

    /// <summary>A 3D texture upload's first slice and slice count (0 = 1) (M22).</summary>
    public int Z, Depth;

    /// <summary>Floats (a viewport's depth range).</summary>
    public float F0, F1;

    /// <summary>A range in an arena or list.</summary>
    public int Data, Length;

    /// <summary>An upload replaces the whole resource, so SDL may cycle it (no wait on frames in flight).</summary>
    public bool Cycle;

    /// <summary>A texture upload of 4×4 blocks: rows in the staging data are whole blocks, so its pitch rounds up to 4 texels.</summary>
    public bool Blocks;
}

/// <summary>A recorded render pass: SDL's target infos, ready for <c>SDL_BeginGPURenderPass</c> (load ops may be patched by a folded clear).</summary>
internal sealed class Sdl3PassRecord
{
    /// <summary>Colour targets 0..<see cref="ColorCount"/>-1.</summary>
    public readonly SDL.GPUColorTargetInfo[] Colors = new SDL.GPUColorTargetInfo[4];

    /// <summary>How many colour targets.</summary>
    public int ColorCount;

    /// <summary>The depth target (with <see cref="HasDepth"/>).</summary>
    public SDL.GPUDepthStencilTargetInfo Depth;

    /// <summary>Whether there is a depth target.</summary>
    public bool HasDepth;

    /// <summary>The target size in pixels.</summary>
    public int Width, Height;

    /// <summary>A debug label, or null.</summary>
    public string? Name;

    /// <summary>Whether it draws to the window's back buffer (<see cref="RenderPassDesc.IsSwapchain"/>).</summary>
    public bool Window;

    /// <summary>Not replayed: an empty window pass whose load ops were folded into the next window pass.</summary>
    public bool Skip;
}

/// <summary>A recorded readback.</summary>
/// <param name="Texture">The native texture to download (the resolved back buffer for the window).</param>
/// <param name="Width">Width.</param>
/// <param name="Height">Height.</param>
/// <param name="Format">The contract format the result reports.</param>
/// <param name="NativeFormat">The SDL format downloaded (D24 is converted to floats).</param>
/// <param name="Window">Whether it reads the window (rows flipped to top-down, and resolved first with MSAA).</param>
/// <param name="Done">The callback.</param>
internal sealed record Sdl3ReadbackRecord(nint Texture, int Width, int Height, TextureFormat Format, SDL.GPUTextureFormat NativeFormat, bool Window,
    Action<ImageData> Done)
{
    /// <summary>The download transfer buffer, set at replay.</summary>
    public nint Transfer { get; set; }
}

/// <summary>
/// Commands recorded for one submission: a frame (replayed at <c>EndFrame</c>) or a load-time batch. Arenas are reused
/// from one submission to the next, so steady frames don't allocate.
/// </summary>
internal sealed class Sdl3Recording
{
    private byte[] _uploads = new byte[64 * 1024];
    private byte[] _uniforms = new byte[64 * 1024];

    /// <summary>The commands, in recording order.</summary>
    public readonly List<Sdl3Command> Commands = [];

    /// <summary>Render passes, by <see cref="Sdl3Op.BeginPass"/>'s index.</summary>
    public readonly List<Sdl3PassRecord> Passes = [];

    /// <summary>Readbacks, by <see cref="Sdl3Op.Readback"/>'s index.</summary>
    public readonly List<Sdl3ReadbackRecord> Readbacks = [];

    /// <summary>Debug group names.</summary>
    public readonly List<string> Strings = [];

    /// <summary>Sampler bindings referenced by the sampler commands.</summary>
    public readonly List<SDL.GPUTextureSamplerBinding> Samplers = [];

    /// <summary>Storage textures and buffers referenced by the storage binding commands (M22).</summary>
    public readonly List<nint> Natives = [];

    /// <summary>Read-write storage textures of the compute passes (M22).</summary>
    public readonly List<SDL.GPUStorageTextureReadWriteBinding> TextureWrites = [];

    /// <summary>Read-write storage buffers of the compute passes (M22).</summary>
    public readonly List<SDL.GPUStorageBufferReadWriteBinding> BufferWrites = [];

    private readonly List<Sdl3PassRecord> _spare = [];

    /// <summary>Bytes in the upload arena.</summary>
    public int UploadBytes { get; private set; }

    /// <summary>Bytes in the uniform arena.</summary>
    public int UniformBytes { get; private set; }

    /// <summary>The upload arena's used bytes.</summary>
    public ReadOnlySpan<byte> Uploads => _uploads.AsSpan(0, UploadBytes);

    /// <summary>The uniform arena's used bytes.</summary>
    public ReadOnlySpan<byte> Uniforms => _uniforms.AsSpan(0, UniformBytes);

    /// <summary>Whether nothing was recorded.</summary>
    public bool IsEmpty => Commands.Count == 0;

    /// <summary>Copies <paramref name="data"/> into the upload arena (16-byte aligned) and returns its offset.</summary>
    public int AddUpload(ReadOnlySpan<byte> data)
    {
        var offset = Append(ref _uploads, UploadBytes, data);
        UploadBytes = offset + data.Length;
        return offset;
    }

    /// <summary>Copies <paramref name="data"/> into the uniform arena (16-byte aligned) and returns its offset.</summary>
    public int AddUniforms(ReadOnlySpan<byte> data)
    {
        var offset = Append(ref _uniforms, UniformBytes, data);
        UniformBytes = offset + data.Length;
        return offset;
    }

    private static int Append(ref byte[] arena, int used, ReadOnlySpan<byte> data)
    {
        var offset = UniformLayout.Align(used, 16);
        var end = offset + data.Length;
        if (end > arena.Length) Array.Resize(ref arena, Math.Max(arena.Length * 2, UniformLayout.Align(end, 4096)));
        data.CopyTo(arena.AsSpan(offset));
        return offset;
    }

    /// <summary>Adds a command.</summary>
    public void Add(in Sdl3Command command) => Commands.Add(command);

    /// <summary>A pass record to fill (reused across submissions).</summary>
    public Sdl3PassRecord NewPass()
    {
        Sdl3PassRecord pass;
        if (_spare.Count > 0)
        {
            pass = _spare[^1];
            _spare.RemoveAt(_spare.Count - 1);
            Array.Clear(pass.Colors);
            pass.Depth = default;
            pass.HasDepth = false;
            pass.ColorCount = 0;
            pass.Name = null;
            pass.Window = false;
            pass.Skip = false;
        }
        else pass = new Sdl3PassRecord();
        Passes.Add(pass);
        return pass;
    }

    /// <summary>Forgets everything recorded, keeping the memory.</summary>
    public void Clear()
    {
        Commands.Clear();
        _spare.AddRange(Passes);
        Passes.Clear();
        Readbacks.Clear();
        Strings.Clear();
        Samplers.Clear();
        Natives.Clear();
        TextureWrites.Clear();
        BufferWrites.Clear();
        UploadBytes = 0;
        UniformBytes = 0;
    }
}

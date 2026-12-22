namespace Yeti.Backend;

/// <summary>A vertex attribute's data type.</summary>
internal enum VertexFormat
{
    /// <summary>One float.</summary>
    Float,

    /// <summary>Two floats.</summary>
    Float2,

    /// <summary>Three floats.</summary>
    Float3,

    /// <summary>Four floats.</summary>
    Float4,

    /// <summary>Four unsigned bytes, normalized to 0..1 (colours).</summary>
    UByte4Norm,

    /// <summary>Four unsigned bytes, as floats 0..255 (bone indices).</summary>
    UByte4,

    /// <summary>Four unsigned shorts, as floats 0..65535 (bone indices of large skeletons).</summary>
    UShort4,
}

/// <summary>Helpers for <see cref="VertexFormat"/>.</summary>
internal static class VertexFormats
{
    /// <summary>Bytes of one attribute value.</summary>
    public static int Size(this VertexFormat format) => format switch
    {
        VertexFormat.Float => 4,
        VertexFormat.Float2 => 8,
        VertexFormat.Float3 => 12,
        VertexFormat.Float4 => 16,
        VertexFormat.UShort4 => 8,
        _ => 4,
    };
}

/// <summary>One attribute read from a stream.</summary>
/// <param name="Location">The shader input location (raylib's 0..7, Yeti's 10..15).</param>
/// <param name="Format">The data type.</param>
/// <param name="Offset">Bytes from the start of the element.</param>
internal readonly record struct VertexAttribute(int Location, VertexFormat Format, int Offset = 0);

/// <summary>One vertex stream (a bound buffer slot): its stride, step rate and the attributes it feeds.</summary>
internal sealed class VertexStream : IEquatable<VertexStream>
{
    /// <summary>Creates a stream.</summary>
    /// <param name="stride">Bytes between elements; 0 = the attributes' packed size.</param>
    /// <param name="perInstance">Advance once per instance instead of per vertex.</param>
    /// <param name="attributes">The attributes it feeds (at least one).</param>
    public VertexStream(int stride, bool perInstance, params VertexAttribute[] attributes)
    {
        if (attributes.Length == 0) throw new ArgumentException("A vertex stream needs at least one attribute.", nameof(attributes));
        Attributes = attributes;
        PerInstance = perInstance;
        if (stride == 0)
            foreach (var a in attributes) stride = Math.Max(stride, a.Offset + a.Format.Size());
        Stride = stride;
    }

    /// <summary>Bytes between elements.</summary>
    public int Stride { get; }

    /// <summary>Advances per instance (instance transforms, colours, bone offsets) rather than per vertex.</summary>
    public bool PerInstance { get; }

    /// <summary>The attributes, in order.</summary>
    public IReadOnlyList<VertexAttribute> Attributes { get; }

    /// <inheritdoc />
    public bool Equals(VertexStream? other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (other is null || other.Stride != Stride || other.PerInstance != PerInstance || other.Attributes.Count != Attributes.Count) return false;
        for (var i = 0; i < Attributes.Count; i++)
            if (Attributes[i] != other.Attributes[i]) return false;
        return true;
    }

    /// <inheritdoc />
    public override bool Equals(object? obj) => Equals(obj as VertexStream);

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Stride);
        hash.Add(PerInstance);
        foreach (var a in Attributes) hash.Add(a);
        return hash.ToHashCode();
    }
}

/// <summary>
/// How a pipeline reads its vertices: up to <see cref="MaxStreams"/> streams, each bound to the buffer slot of the same
/// index by <see cref="ICommandList.BindVertexBuffers"/>. Non-interleaved (raylib's <c>Mesh</c>: one stream per
/// attribute) and interleaved layouts both work. Compared by value, so equal layouts share pipelines and GL VAOs.
/// </summary>
internal sealed class VertexLayout : IEquatable<VertexLayout>
{
    /// <summary>The most streams a layout may have.</summary>
    public const int MaxStreams = 8;

    /// <summary>Creates a layout from its streams.</summary>
    public VertexLayout(params VertexStream[] streams)
    {
        if (streams.Length > MaxStreams) throw new ArgumentException($"At most {MaxStreams} vertex streams.", nameof(streams));
        Streams = streams;
        var hash = new HashCode();
        foreach (var s in streams) hash.Add(s);
        _hash = hash.ToHashCode(); // immutable: hashed once, since pipeline and VAO lookups hash it per draw
    }

    private readonly int _hash;

    /// <summary>A layout with no vertex input (the vertex shader makes its vertices from <c>gl_VertexID</c>).</summary>
    public static VertexLayout Empty { get; } = new();

    /// <summary>The streams; stream <c>i</c> reads the buffer bound at slot <c>i</c>.</summary>
    public IReadOnlyList<VertexStream> Streams { get; }

    /// <inheritdoc />
    public bool Equals(VertexLayout? other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (other is null || other._hash != _hash || other.Streams.Count != Streams.Count) return false;
        for (var i = 0; i < Streams.Count; i++)
            if (!Streams[i].Equals(other.Streams[i])) return false;
        return true;
    }

    /// <inheritdoc />
    public override bool Equals(object? obj) => Equals(obj as VertexLayout);

    /// <inheritdoc />
    public override int GetHashCode() => _hash;
}

/// <summary>Primitive topology.</summary>
internal enum Primitive
{
    /// <summary>Triangle list.</summary>
    Triangles,

    /// <summary>Line list.</summary>
    Lines,

    /// <summary>Point list.</summary>
    Points,
}

/// <summary>Blend factors.</summary>
internal enum BlendFactor
{
    /// <summary>0.</summary>
    Zero,

    /// <summary>1.</summary>
    One,

    /// <summary>Source colour.</summary>
    SrcColor,

    /// <summary>1 - source colour.</summary>
    OneMinusSrcColor,

    /// <summary>Source alpha.</summary>
    SrcAlpha,

    /// <summary>1 - source alpha.</summary>
    OneMinusSrcAlpha,

    /// <summary>Destination colour.</summary>
    DstColor,

    /// <summary>1 - destination colour.</summary>
    OneMinusDstColor,

    /// <summary>Destination alpha.</summary>
    DstAlpha,

    /// <summary>1 - destination alpha.</summary>
    OneMinusDstAlpha,
}

/// <summary>Blend equations.</summary>
internal enum BlendOp
{
    /// <summary>src + dst.</summary>
    Add,

    /// <summary>src - dst.</summary>
    Subtract,

    /// <summary>dst - src.</summary>
    ReverseSubtract,

    /// <summary>min(src, dst).</summary>
    Min,

    /// <summary>max(src, dst).</summary>
    Max,
}

/// <summary>Blending: off, one of raylib's modes, or custom factors per RGB and per alpha.</summary>
/// <param name="Enabled">Whether blending is on (off = the fragment replaces the target).</param>
/// <param name="SrcRgb">Source factor for RGB.</param>
/// <param name="DstRgb">Destination factor for RGB.</param>
/// <param name="OpRgb">Equation for RGB.</param>
/// <param name="SrcAlpha">Source factor for alpha.</param>
/// <param name="DstAlpha">Destination factor for alpha.</param>
/// <param name="OpAlpha">Equation for alpha.</param>
internal readonly record struct BlendState(
    bool Enabled, BlendFactor SrcRgb, BlendFactor DstRgb, BlendOp OpRgb, BlendFactor SrcAlpha, BlendFactor DstAlpha, BlendOp OpAlpha)
{
    /// <summary>No blending.</summary>
    public static BlendState None => default;

    /// <summary>raylib's <c>BLEND_ALPHA</c>: <c>glBlendFunc(GL_SRC_ALPHA, GL_ONE_MINUS_SRC_ALPHA)</c>, the same factors for colour and alpha.</summary>
    public static BlendState Alpha => new(true, BlendFactor.SrcAlpha, BlendFactor.OneMinusSrcAlpha, BlendOp.Add, BlendFactor.SrcAlpha, BlendFactor.OneMinusSrcAlpha, BlendOp.Add);

    /// <summary>raylib's <c>BLEND_ADDITIVE</c>: src·a + dst.</summary>
    public static BlendState Additive => new(true, BlendFactor.SrcAlpha, BlendFactor.One, BlendOp.Add, BlendFactor.SrcAlpha, BlendFactor.One, BlendOp.Add);

    /// <summary>raylib's <c>BLEND_MULTIPLIED</c>: src·dst + dst·(1-a).</summary>
    public static BlendState Multiply => new(true, BlendFactor.DstColor, BlendFactor.OneMinusSrcAlpha, BlendOp.Add, BlendFactor.DstColor, BlendFactor.OneMinusSrcAlpha, BlendOp.Add);


    /// <summary>The same factors with blending off are the same state: compare only what applies.</summary>
    public bool SameFunction(in BlendState other) =>
        SrcRgb == other.SrcRgb && DstRgb == other.DstRgb && OpRgb == other.OpRgb && SrcAlpha == other.SrcAlpha && DstAlpha == other.DstAlpha && OpAlpha == other.OpAlpha;
}

/// <summary>Depth testing and writing.</summary>
/// <param name="Test">Whether fragments are tested against the depth buffer.</param>
/// <param name="Write">Whether passing fragments write their depth.</param>
/// <param name="Compare">The test.</param>
internal readonly record struct DepthState(bool Test, bool Write, CompareOp Compare = CompareOp.LessEqual)
{
    /// <summary>No test, no write (2D, post-processing).</summary>
    public static DepthState None => new(false, false);

    /// <summary>Test LessEqual and write (opaque 3D; raylib's GL default function is <c>GL_LEQUAL</c>).</summary>
    public static DepthState Default => new(true, true);

    /// <summary>Test LessEqual, don't write (transparent 3D, particles).</summary>
    public static DepthState ReadOnly => new(true, false);
}

/// <summary>Face culling.</summary>
internal enum CullMode
{
    /// <summary>Draw both faces.</summary>
    None,

    /// <summary>Cull back faces (3D on screen).</summary>
    Back,

    /// <summary>Cull front faces (3D off-screen with the GL Y flip; shadow passes).</summary>
    Front,
}

/// <summary>Which colour channels are written.</summary>
[Flags]
internal enum ColorMask
{
    /// <summary>No colour writes (depth-only clears and passes).</summary>
    None = 0,

    /// <summary>Red.</summary>
    R = 1,

    /// <summary>Green.</summary>
    G = 2,

    /// <summary>Blue.</summary>
    B = 4,

    /// <summary>Alpha.</summary>
    A = 8,

    /// <summary>All four.</summary>
    All = R | G | B | A,
}

/// <summary>The attachment formats a pipeline renders into; must match the pass it is used in.</summary>
/// <param name="Color0">First colour attachment (<see cref="TextureFormat.None"/> = none).</param>
/// <param name="Color1">Second.</param>
/// <param name="Color2">Third.</param>
/// <param name="Color3">Fourth.</param>
/// <param name="Depth">Depth attachment (<see cref="TextureFormat.None"/> = none).</param>
internal readonly record struct TargetFormats(
    TextureFormat Color0, TextureFormat Color1 = TextureFormat.None, TextureFormat Color2 = TextureFormat.None,
    TextureFormat Color3 = TextureFormat.None, TextureFormat Depth = TextureFormat.None);

/// <summary>
/// An immutable pipeline description, cached by value by <see cref="IGpuDevice.GetPipeline"/>. On GL it is a state
/// block applied by diffing against the last one (<see cref="PipelineDiff"/>); on SDL3 a graphics pipeline object.
/// </summary>
/// <param name="Shader">The program.</param>
/// <param name="Layout">The vertex streams.</param>
/// <param name="Primitive">Topology.</param>
/// <param name="Blend">Blending.</param>
/// <param name="Depth">Depth test and write.</param>
/// <param name="Cull">Face culling. Off-screen 3D on a backend with <see cref="GpuConventions.OffscreenFlipY"/> culls Front.</param>
/// <param name="FrontCcw">Counter-clockwise triangles face front (GL's default).</param>
/// <param name="ColorWrite">Which channels are written.</param>
/// <param name="Targets">The attachment formats.</param>
/// <param name="SampleCount">The attachments' sample count.</param>
/// <param name="AlphaToCoverage">
/// M24 A1: the first colour output's alpha becomes the fragment's sample coverage where the pass is multisampled (the
/// native backend; others ignore it, as does a single-sampled pass). Use it with <see cref="BlendState.None"/>.
/// </param>
internal readonly record struct PipelineDesc(
    GpuShader Shader, VertexLayout Layout, Primitive Primitive, BlendState Blend, DepthState Depth, CullMode Cull, bool FrontCcw,
    ColorMask ColorWrite, TargetFormats Targets, int SampleCount = 1, bool AlphaToCoverage = false);

/// <summary>The groups of GL state that differ between two pipelines.</summary>
[Flags]
internal enum PipelineChanges
{
    /// <summary>Nothing to apply.</summary>
    None = 0,

    /// <summary>The program.</summary>
    Program = 1 << 0,

    /// <summary>The vertex layout (GL: the VAO).</summary>
    Layout = 1 << 1,

    /// <summary>Blending on/off.</summary>
    BlendEnable = 1 << 2,

    /// <summary>Blend factors or equations (only when blending is on).</summary>
    BlendFunction = 1 << 3,

    /// <summary>Depth test on/off.</summary>
    DepthTest = 1 << 4,

    /// <summary>Depth write mask.</summary>
    DepthWrite = 1 << 5,

    /// <summary>Depth comparison (only when the test is on).</summary>
    DepthCompare = 1 << 6,

    /// <summary>Culling on/off.</summary>
    CullEnable = 1 << 7,

    /// <summary>Which face is culled (only when culling is on).</summary>
    CullFace = 1 << 8,

    /// <summary>Front-face winding.</summary>
    FrontFace = 1 << 9,

    /// <summary>The colour write mask.</summary>
    ColorWrite = 1 << 10,

    /// <summary>Everything (after the state cache was invalidated).</summary>
    All = (1 << 11) - 1,
}

/// <summary>
/// Pipeline diffing for state-machine backends (GL): which state has to be set to go from the pipeline last applied
/// to the next one. Factors that don't apply (blend factors with blending off, the depth function with the test off,
/// the culled face with culling off) are not compared, so switching between such pipelines costs nothing; the GL
/// device then remembers the state actually in the context, not the pipeline's unused fields.
/// </summary>
internal static class PipelineDiff
{
    /// <summary>
    /// The changes needed to go from <paramref name="applied"/> (null after the state cache was invalidated: everything
    /// is applied) to <paramref name="next"/>.
    /// </summary>
    public static PipelineChanges Compute(in PipelineDesc? applied, in PipelineDesc next)
    {
        if (applied is not { } a) return PipelineChanges.All;
        var c = PipelineChanges.None;
        if (a.Shader != next.Shader) c |= PipelineChanges.Program;
        if (!Equals(a.Layout, next.Layout)) c |= PipelineChanges.Layout;
        if (a.Blend.Enabled != next.Blend.Enabled) c |= PipelineChanges.BlendEnable;
        if (next.Blend.Enabled && !a.Blend.SameFunction(next.Blend)) c |= PipelineChanges.BlendFunction;
        if (a.Depth.Test != next.Depth.Test) c |= PipelineChanges.DepthTest;
        if (a.Depth.Write != next.Depth.Write) c |= PipelineChanges.DepthWrite;
        if (next.Depth.Test && a.Depth.Compare != next.Depth.Compare) c |= PipelineChanges.DepthCompare;
        if ((a.Cull != CullMode.None) != (next.Cull != CullMode.None)) c |= PipelineChanges.CullEnable;
        if (next.Cull != CullMode.None && a.Cull != next.Cull) c |= PipelineChanges.CullFace;
        if (a.FrontCcw != next.FrontCcw) c |= PipelineChanges.FrontFace;
        if (a.ColorWrite != next.ColorWrite) c |= PipelineChanges.ColorWrite;
        return c;
    }

    /// <summary>
    /// What the context holds after applying <paramref name="changes"/> of <paramref name="next"/> on top of
    /// <paramref name="applied"/>: fields that weren't applied keep their old values, so the next diff compares
    /// against the real GL state.
    /// </summary>
    public static PipelineDesc Merge(in PipelineDesc? applied, in PipelineDesc next, PipelineChanges changes)
    {
        if (applied is not { } a || changes == PipelineChanges.All) return next;
        var blend = (changes & PipelineChanges.BlendFunction) != 0 ? next.Blend : a.Blend with { Enabled = next.Blend.Enabled };
        var depth = next.Depth with { Compare = (changes & PipelineChanges.DepthCompare) != 0 ? next.Depth.Compare : a.Depth.Compare };
        return next with { Blend = blend, Depth = depth };
    }
}

/// <summary>
/// Pipelines cached by <see cref="PipelineDesc"/> value: the same description always gets the same handle. Shared by
/// the devices; the backend's record for each pipeline comes from <c>create</c>.
/// </summary>
/// <typeparam name="T">The backend's pipeline record.</typeparam>
internal sealed class PipelineCache<T>(Func<PipelineDesc, T> create, Action<T>? release = null)
{
    private readonly Dictionary<PipelineDesc, GpuPipeline> _byDesc = [];
    private readonly HandlePool<(PipelineDesc Desc, T Item)> _pool = new(p => release?.Invoke(p.Item));

    /// <summary>Distinct pipelines created.</summary>
    public int Count => _byDesc.Count;

    /// <summary>Pipelines removed (with their shader) but not yet freed by <see cref="Collect"/>.</summary>
    public int PendingCount => _pool.PendingCount;

    /// <summary>The pipeline for <paramref name="desc"/>, created on first use.</summary>
    public GpuPipeline Get(in PipelineDesc desc)
    {
        if (_byDesc.TryGetValue(desc, out var existing)) return existing;
        var handle = new GpuPipeline(_pool.Add((desc, create(desc))));
        _byDesc.Add(desc, handle);
        return handle;
    }

    /// <summary>Whether <paramref name="pipeline"/> is a live handle from this cache.</summary>
    public bool IsValid(GpuPipeline pipeline) => _pool.IsValid(pipeline.Value);

    /// <summary>The description and record behind <paramref name="pipeline"/>.</summary>
    public ref (PipelineDesc Desc, T Item) Get(GpuPipeline pipeline) => ref _pool.Get(pipeline.Value);

    /// <summary>
    /// Drops every pipeline that uses <paramref name="shader"/> (the shader was destroyed): their handles become stale and
    /// the records are released at <paramref name="frame"/>'s collection.
    /// </summary>
    public void RemoveShader(GpuShader shader, long frame)
    {
        List<PipelineDesc>? dead = null;
        foreach (var (desc, handle) in _byDesc)
            if (desc.Shader == shader)
            {
                (dead ??= []).Add(desc);
                _pool.Destroy(handle.Value, frame);
            }
        if (dead != null)
            foreach (var d in dead) _byDesc.Remove(d);
    }

    /// <summary>Releases destroyed pipelines from frames up to <paramref name="completedFrame"/>.</summary>
    public void Collect(long completedFrame) => _pool.Collect(completedFrame);

    /// <summary>Releases everything.</summary>
    public void Clear()
    {
        _byDesc.Clear();
        _pool.Clear();
    }
}

/// <summary>What happens to an attachment's contents when a pass begins.</summary>
internal enum LoadOp
{
    /// <summary>Keep them (GL: nothing to do).</summary>
    Load,

    /// <summary>Clear them to the attachment's clear value.</summary>
    Clear,

    /// <summary>Undefined: the pass overwrites everything it reads.</summary>
    DontCare,
}

/// <summary>What happens to an attachment's contents when a pass ends.</summary>
internal enum StoreOp
{
    /// <summary>Keep them.</summary>
    Store,

    /// <summary>Discard them (depth that nothing reads later).</summary>
    DontCare,

    /// <summary>Resolve the multisampled attachment into <see cref="ColorAttachment.Resolve"/>, discarding it.</summary>
    Resolve,
}

/// <summary>A colour attachment of a pass.</summary>
/// <param name="Texture">The target; default = the swapchain (the window).</param>
/// <param name="Load">Load operation.</param>
/// <param name="Store">Store operation.</param>
/// <param name="ClearColor">The clear value with <see cref="LoadOp.Clear"/>.</param>
/// <param name="Resolve">The 1-sample texture a multisampled target resolves into with <see cref="StoreOp.Resolve"/>.</param>
internal readonly record struct ColorAttachment(GpuTexture Texture, LoadOp Load = LoadOp.Load, StoreOp Store = StoreOp.Store, Color ClearColor = default, GpuTexture Resolve = default);

/// <summary>The depth attachment of a pass.</summary>
/// <param name="Texture">The depth texture; default = none (or the swapchain's depth buffer when the colour is the swapchain).</param>
/// <param name="Load">Load operation.</param>
/// <param name="Store">Store operation.</param>
/// <param name="ClearDepth">The clear value with <see cref="LoadOp.Clear"/>.</param>
internal readonly record struct DepthAttachment(GpuTexture Texture, LoadOp Load = LoadOp.Load, StoreOp Store = StoreOp.Store, float ClearDepth = 1f);

/// <summary>
/// A render pass: up to four colour attachments (or the swapchain) and an optional depth attachment. Every draw happens
/// inside one. The swapchain pass is the one whose first colour texture is default.
/// </summary>
/// <param name="ColorCount">How many of <see cref="Color0"/>..<see cref="Color3"/> are used (0 = depth only).</param>
/// <param name="Color0">First colour attachment.</param>
/// <param name="Depth">Depth attachment, or default for none.</param>
/// <param name="Color1">Second.</param>
/// <param name="Color2">Third.</param>
/// <param name="Color3">Fourth.</param>
/// <param name="Name">A debug label.</param>
/// <param name="ShadingRate">
/// M23b B4: a shading-rate image (<see cref="TextureUsage.ShadingRate"/>) the pass's draws shade at, on a device with
/// <see cref="GpuFeatures2.VariableRateShading"/>, when the frame recorder replays the pass as a graph render pass (the
/// native full tier). Default none. The portable tier, the native device's v1 render passes and islands ignore it.
/// </param>
internal readonly record struct RenderPassDesc(
    int ColorCount, ColorAttachment Color0, DepthAttachment Depth = default, ColorAttachment Color1 = default,
    ColorAttachment Color2 = default, ColorAttachment Color3 = default, string? Name = null, GpuTexture ShadingRate = default)
{
    /// <summary>The colour attachment at <paramref name="index"/> (0..3).</summary>
    public ColorAttachment Color(int index) => index switch
    {
        0 => Color0,
        1 => Color1,
        2 => Color2,
        3 => Color3,
        _ => throw new ArgumentOutOfRangeException(nameof(index)),
    };

    /// <summary>Whether this pass draws to the window.</summary>
    public bool IsSwapchain => ColorCount > 0 && Color0.Texture.IsNull;

    /// <summary>A pass that draws into the window, keeping (or clearing) what is there.</summary>
    public static RenderPassDesc Swapchain(LoadOp load = LoadOp.Load, Color clear = default) =>
        new(1, new ColorAttachment(default, load, StoreOp.Store, clear), new DepthAttachment(default, load), Name: "swapchain");
}

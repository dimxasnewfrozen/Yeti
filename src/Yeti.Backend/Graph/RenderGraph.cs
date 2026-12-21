using System.Runtime.InteropServices;

namespace Yeti.Backend;

/// <summary>
/// The render graph (D-077; docs/design/native-vulkan.md D5): a frame's passes declare the textures and buffers they read
/// and write, and the graph derives the rest. Backend-agnostic, internal, and unit-tested without a GPU.
/// </summary>
/// <remarks>
/// <para><b>Use, once per frame (or per sub-frame):</b> <see cref="Reset"/>; import persistent resources
/// (<see cref="Import(GpuTexture, in TextureDesc, string?, ImportFlags)"/>) and declare transient ones
/// (<see cref="CreateTexture"/>, <see cref="CreateBuffer"/>); add passes with their declarations
/// (<see cref="AddRenderPass"/>, <see cref="AddComputePass"/>, <see cref="AddCopyPass"/>, <see cref="AddIsland"/>,
/// <see cref="AddClear(string, GraphTexture, Color)"/>); <see cref="Compile"/> for the device's caps; then
/// <see cref="Execute"/> inside the device's open frame.</para>
/// <para><b>Compile</b> (no allocations in a steady frame, rule 7):
/// <list type="number">
/// <item>checks the declarations (<see cref="GraphRule"/>);</item>
/// <item>folds a clear-only pass into the next pass's load operation (SDL3's clear folding, now graph-wide);</item>
/// <item>culls passes whose outputs nobody reads (a pass is kept when it writes an import, is an island, or is marked <c>NeverCull</c>);</item>
/// <item>keeps declaration order (no reordering in M23);</item>
/// <item>allocates transients from a pool kept across frames, giving one physical resource to transients of one
/// description whose lifetimes don't overlap (aliasing at the resource level; memory-level aliasing of different
/// descriptions through VMA is design D5's phase 2);</item>
/// <item>on the full tier, derives synchronization2 barriers and image layouts from the read/write hazards, with each
/// read barrier covering every reader up to the next write;</item>
/// <item>on the portable tier, marks compute passes whose dispatches must each get their own v1 compute pass (SDL_gpu
/// doesn't order dispatches within a pass, D-076 S2/S6) and checks SDL_gpu's one-consumer rule;</item>
/// <item>brackets passes with GPU timestamps and debug labels.</item>
/// </list></para>
/// <para><b>v1 islands and imports (D-077 A4):</b> imported textures enter in the v1 device's resting layout
/// (<see cref="GraphLayouts.Resting"/>) with their writes already visible (the v1 shim's barriers end that way), and leave
/// in it. Before an island every resource goes back to rest; after it the graph assumes nothing.</para>
/// </remarks>
internal sealed partial class RenderGraph
{
    /// <summary>The timestamp query id of the first pass's begin mark, for graphs that don't name their own (clear of the profiler's ids).</summary>
    public const int DefaultTimestampBase = 1 << 16;

    private struct ResourceEntry
    {
        public string? Name;
        public bool IsBuffer;
        public bool Imported;
        public ImportFlags Flags;
        public GpuTexture Texture;
        public GpuBuffer Buffer;
        public TextureDesc TextureDesc;
        public BufferDesc BufferDesc;

        // Compile results.
        public int Physical;
        public int First, Last; // live ordinals of the first and last use, -1 when unused
        public bool Declared; // some pass declares it
        public TextureUsage TextureUsage;
        public BufferUsage BufferUsage;
    }

    private struct PassEntry
    {
        public string Name;
        public GraphPassKind Kind;
        public Action<GraphContext, object?>? Body;
        public object? State;
        public int UseStart, UseCount;
        public bool NeverCull, Independent, V1Conventions;

        // Compile results.
        public bool Skipped, Folded, Live, Dependent;
        public int Ordinal;
        public int BarrierStart, BarrierCount;
        public int TimestampBegin;
    }

    private struct UseEntry
    {
        public int Resource;
        public GraphUsage Usage;
        public LoadOp Load;
        public StoreOp Store;
        public Color ClearColor;
        public float ClearDepth;
        public int Slot; // colour attachment index, or storage slot
        public int Mip;
        public int Resolve; // the resolve target's resource for a colour attachment, else -1
    }

    /// <summary>A transient's physical resource, kept across frames.</summary>
    private sealed class PoolSlot
    {
        public bool IsBuffer;
        public TextureDesc TextureDesc;
        public BufferDesc BufferDesc;
        public GpuTexture Texture;
        public GpuBuffer Buffer;
        public int BusyUntil = -1; // the live ordinal its current transient ends at, this compile
        public bool UsedThisCompile;
        public long LastUsed; // the execution it was last used in
    }

    private readonly List<ResourceEntry> _resources = [];
    private readonly List<PassEntry> _passes = [];
    private readonly List<UseEntry> _uses = [];
    private readonly List<GraphError> _errors = [];
    private readonly List<PoolSlot> _pool = [];
    private readonly GraphContext _context;
    private readonly CheckedEncoder _checked;
    private GpuCaps2 _caps;
    private bool _compiled;
    private int _declarationErrors; // the first findings in _errors are the declarations'; the rest are the last compile's and execution's
    private long _executions;

    /// <summary>Creates a graph whose timestamp queries start at <paramref name="timestampBase"/> (two per pass).</summary>
    public RenderGraph(int timestampBase = DefaultTimestampBase)
    {
        TimestampBase = timestampBase;
        _context = new GraphContext(this);
        _checked = new CheckedEncoder(this);
    }

    /// <summary>The query id of the first pass's begin timestamp; pass <c>k</c> (in execution order) uses <c>base + 2k</c> and <c>base + 2k + 1</c>.</summary>
    public int TimestampBase { get; }

    /// <summary>
    /// Whether <see cref="Execute"/> labels each pass (a debug group) and times it (two timestamps, assigned at
    /// <see cref="Compile"/>). Default true. The <see cref="FrameRecorder"/> turns them off on the portable tier unless
    /// asked (<see cref="FrameRecorder.PortableMarkers"/>), so GL and SDL3 receive the commands they did before M23.
    /// </summary>
    public bool PassMarkers
    {
        get => _passMarkers;
        set
        {
            if (_passMarkers == value) return;
            _passMarkers = value;
            _compiled = false;
        }
    }

    private bool _passMarkers = true;

    /// <summary>What the last <see cref="Compile"/> and <see cref="Execute"/> found (declaration, compile and runtime findings).</summary>
    public IReadOnlyList<GraphError> Errors => _errors;

    /// <summary>Whether the last compile found anything that isn't a warning (then <see cref="Execute"/> refuses to run).</summary>
    public bool HasErrors
    {
        get
        {
            foreach (var e in _errors)
                if (!e.IsWarning) return true;
            return false;
        }
    }

    /// <summary>Passes declared since <see cref="Reset"/>.</summary>
    public int PassCount => _passes.Count;

    /// <summary>Clear passes folded into a later pass's load operation by the last compile.</summary>
    public int FoldedClears { get; private set; }

    /// <summary>Passes culled by the last compile (their outputs had no reader).</summary>
    public int CulledPasses { get; private set; }

    /// <summary>Transients that got a physical resource another transient used earlier in the frame (the last compile).</summary>
    public int AliasedTransients { get; private set; }

    /// <summary>Physical resources the transient pool holds (they persist across frames).</summary>
    public int PoolSize => _pool.Count;

    /// <summary>Timed passes the last compile dropped because the device's timestamp capacity was reached.</summary>
    public int TimestampOverflow { get; private set; }

    // ------------------------------------------------------------------ declaring

    /// <summary>Starts a new frame's graph: forgets the passes, resources and findings (the transient pool stays).</summary>
    public void Reset()
    {
        _resources.Clear();
        _passes.Clear();
        _uses.Clear();
        _errors.Clear();
        _declarationErrors = 0;
        _barriers.Clear();
        _compiled = false;
        FoldedClears = CulledPasses = AliasedTransients = TimestampOverflow = 0;
    }

    /// <summary>
    /// Imports a persistent texture (a camera target, the IBL atlas, a shadow atlas, the window's back buffer).
    /// <paramref name="desc"/> is its v1 description (<see cref="IGpuDevice.Describe"/>), which gives its resting layout.
    /// Importing one texture twice gives the same graph texture.
    /// </summary>
    public GraphTexture Import(GpuTexture texture, in TextureDesc desc, string? name = null, ImportFlags flags = ImportFlags.None)
    {
        for (var i = 0; i < _resources.Count; i++)
            if (_resources[i].Imported && !_resources[i].IsBuffer && _resources[i].Texture == texture) return new GraphTexture(i + 1);
        if (texture.IsNull) DeclarationError(GraphRule.InvalidDeclaration, null, $"Import '{name}': a null texture.");
        _resources.Add(new ResourceEntry { Name = name ?? desc.Name, Imported = true, Flags = flags, Texture = texture, TextureDesc = desc });
        return new GraphTexture(_resources.Count);
    }

    /// <summary>Imports a persistent buffer (meshes, particle state, indirect arguments).</summary>
    public GraphBuffer Import(GpuBuffer buffer, in BufferDesc desc, string? name = null, ImportFlags flags = ImportFlags.None)
    {
        for (var i = 0; i < _resources.Count; i++)
            if (_resources[i].Imported && _resources[i].IsBuffer && _resources[i].Buffer == buffer) return new GraphBuffer(i + 1);
        if (buffer.IsNull) DeclarationError(GraphRule.InvalidDeclaration, null, $"Import '{name}': a null buffer.");
        _resources.Add(new ResourceEntry { Name = name ?? desc.Name, IsBuffer = true, Imported = true, Flags = flags, Buffer = buffer, BufferDesc = desc });
        return new GraphBuffer(_resources.Count);
    }

    /// <summary>
    /// Imports an acceleration structure (M23b B1) as the buffer that stands for it (<paramref name="storage"/>, from
    /// <see cref="IGpuDevice2.StorageOf"/>): declare <see cref="GraphUsage.AccelerationStructureWrite"/> on the pass that
    /// builds it (<see cref="GraphPassBuilder.Builds"/>) and <see cref="GraphUsage.AccelerationStructureRead"/> on the passes
    /// that trace it.
    /// </summary>
    public GraphBuffer ImportAccelerationStructure(GpuBuffer storage, string? name = null) =>
        Import(storage, new BufferDesc(1, BufferUsage.None, Name: name), name);

    /// <summary>
    /// Declares a transient texture: the graph makes it (from its pool) for the passes that use it. Its usage is what
    /// <paramref name="desc"/> asks plus what the declarations need; its contents start undefined each frame.
    /// </summary>
    public GraphTexture CreateTexture(in TextureDesc desc)
    {
        if (desc.Width <= 0 || desc.Height <= 0) DeclarationError(GraphRule.InvalidDeclaration, null, $"CreateTexture '{desc.Name}': {desc.Width}×{desc.Height}.");
        _resources.Add(new ResourceEntry { Name = desc.Name, TextureDesc = desc });
        return new GraphTexture(_resources.Count);
    }

    /// <summary>Declares a transient buffer of <paramref name="size"/> bytes (usage from the declarations).</summary>
    public GraphBuffer CreateBuffer(int size, string? name = null)
    {
        if (size <= 0) DeclarationError(GraphRule.InvalidDeclaration, null, $"CreateBuffer '{name}': {size} bytes.");
        _resources.Add(new ResourceEntry { Name = name, IsBuffer = true, BufferDesc = new BufferDesc(size, BufferUsage.None, Name: name) });
        return new GraphBuffer(_resources.Count);
    }

    /// <summary>Adds a render pass; declare its attachments and reads on the returned builder.</summary>
    public GraphPassBuilder AddRenderPass(string name, Action<GraphContext, object?>? body, object? state = null) => Add(name, GraphPassKind.Render, body, state);

    /// <summary>Adds a compute pass; declare its storage writes and reads on the returned builder.</summary>
    public GraphPassBuilder AddComputePass(string name, Action<GraphContext, object?>? body, object? state = null) => Add(name, GraphPassKind.Compute, body, state);

    /// <summary>Adds a copy pass (copies and blits); declare its sources and destinations on the returned builder.</summary>
    public GraphPassBuilder AddCopyPass(string name, Action<GraphContext, object?>? body, object? state = null) => Add(name, GraphPassKind.Copy, body, state);

    /// <summary>
    /// Adds a v1 island: <paramref name="body"/> runs v1 code with <see cref="GraphContext.Island"/> (it begins and ends its
    /// own v1 passes). Declare what it reads and writes by hand (<see cref="GraphPassBuilder.Reads(GraphTexture)"/>,
    /// <see cref="GraphPassBuilder.Writes(GraphTexture)"/>); it owns whole targets. Islands are never culled.
    /// </summary>
    public GraphPassBuilder AddIsland(string name, Action<GraphContext, object?> body, object? state = null) => Add(name, GraphPassKind.Island, body, state);

    /// <summary>Clears <paramref name="target"/> to <paramref name="color"/>: folded into the next pass's load operation when that pass loads it as an attachment.</summary>
    public void AddClear(string name, GraphTexture target, Color color)
    {
        Add(name, GraphPassKind.Clear, null, null);
        AddUse(target.Id - 1, GraphUsage.ColorAttachment, LoadOp.Clear, StoreOp.Store, color, 0, 0, 0, -1);
    }

    /// <summary>Clears the depth texture <paramref name="target"/> to <paramref name="depth"/> (<see cref="GpuConventions2.FarDepth"/> for "far").</summary>
    public void AddClear(string name, GraphTexture target, float depth)
    {
        Add(name, GraphPassKind.Clear, null, null);
        AddUse(target.Id - 1, GraphUsage.DepthAttachment, LoadOp.Clear, StoreOp.Store, default, depth, 0, 0, -1);
    }

    private GraphPassBuilder Add(string name, GraphPassKind kind, Action<GraphContext, object?>? body, object? state)
    {
        _compiled = false;
        _passes.Add(new PassEntry { Name = name, Kind = kind, Body = body, State = state, UseStart = _uses.Count, TimestampBegin = -1 });
        return new GraphPassBuilder(this, _passes.Count - 1);
    }

    /// <summary>Adds a declaration to pass <paramref name="pass"/> (the builder's), which must be the last pass added.</summary>
    internal void Declare(int pass, int resource, GraphUsage usage, LoadOp load = LoadOp.Load, StoreOp store = StoreOp.Store, Color clear = default,
        float clearDepth = 1f, int slot = 0, int mip = 0, int resolve = -1)
    {
        if (pass != _passes.Count - 1)
            throw new InvalidOperationException($"Declarations for pass '{_passes[pass].Name}' after another pass was added: declare a pass's resources before adding the next.");
        AddUse(resource, usage, load, store, clear, clearDepth, slot, mip, resolve);
    }

    private void AddUse(int resource, GraphUsage usage, LoadOp load, StoreOp store, Color clear, float clearDepth, int slot, int mip, int resolve)
    {
        var pass = _passes.Count - 1;
        ref var p = ref CollectionsMarshal.AsSpan(_passes)[pass];
        if ((uint)resource >= (uint)_resources.Count)
        {
            DeclarationError(GraphRule.InvalidDeclaration, p.Name, $"{usage} of a resource that isn't in this graph.");
            return;
        }
        _compiled = false;
        _uses.Add(new UseEntry
        {
            Resource = resource, Usage = usage, Load = load, Store = store, ClearColor = clear, ClearDepth = clearDepth, Slot = slot, Mip = mip, Resolve = resolve,
        });
        p.UseCount++;
    }

    /// <summary>Marks the pass as having side effects: never culled.</summary>
    internal void SetNeverCull(int pass) => CollectionsMarshal.AsSpan(_passes)[pass].NeverCull = true;

    /// <summary>Marks a compute pass's dispatches independent: no ordering between them.</summary>
    internal void SetIndependent(int pass) => CollectionsMarshal.AsSpan(_passes)[pass].Independent = true;

    /// <summary>Marks a render pass as drawing in v1's conventions (<see cref="GraphPassBuilder.V1Conventions"/>).</summary>
    internal void SetV1Conventions(int pass)
    {
        ref var p = ref CollectionsMarshal.AsSpan(_passes)[pass];
        if (p.Kind != GraphPassKind.Render) DeclarationError(GraphRule.InvalidDeclaration, p.Name, "V1Conventions on a pass that isn't a render pass.");
        else p.V1Conventions = true;
    }

    /// <summary>Whether render pass <paramref name="pass"/> draws in v1's conventions.</summary>
    public bool HasV1Conventions(int pass) => _passes[pass].V1Conventions;

    /// <summary>The kind of pass <paramref name="pass"/>.</summary>
    internal GraphPassKind KindOf(int pass) => _passes[pass].Kind;

    /// <summary>The number of colour attachments pass <paramref name="pass"/> declared so far.</summary>
    internal int ColorCount(int pass)
    {
        var p = _passes[pass];
        var count = 0;
        for (var i = p.UseStart; i < p.UseStart + p.UseCount; i++)
            if (_uses[i].Usage == GraphUsage.ColorAttachment) count++;
        return count;
    }

    private void Error(GraphRule rule, string? pass, string message) => _errors.Add(new GraphError(rule, pass, message));

    /// <summary>A finding made while declaring: kept across compiles (a compile replaces only its own findings).</summary>
    private void DeclarationError(GraphRule rule, string? pass, string message)
    {
        _errors.Insert(_declarationErrors, new GraphError(rule, pass, message));
        _declarationErrors++;
    }

    // ------------------------------------------------------------------ reading the compiled graph (tests, the device)

    /// <summary>Whether pass <paramref name="pass"/> (declaration index) runs after the last compile.</summary>
    public bool IsLive(int pass) => _passes[pass].Live;

    /// <summary>The name of pass <paramref name="pass"/>.</summary>
    public string PassName(int pass) => _passes[pass].Name;

    /// <summary>The barriers the last compile placed before pass <paramref name="pass"/> (declaration index; empty on the portable tier).</summary>
    public ReadOnlySpan<GraphBarrier> BarriersBefore(int pass)
    {
        var p = _passes[pass];
        return CollectionsMarshal.AsSpan(_barriers).Slice(p.BarrierStart, p.BarrierCount);
    }

    /// <summary>The barriers after the last pass, which return every resource to its resting (or presentation) state.</summary>
    public ReadOnlySpan<GraphBarrier> FinalBarriers => CollectionsMarshal.AsSpan(_barriers).Slice(_finalStart, _barriers.Count - _finalStart);

    /// <summary>All barriers of the last compile, in order.</summary>
    public ReadOnlySpan<GraphBarrier> AllBarriers => CollectionsMarshal.AsSpan(_barriers);

    /// <summary>The physical resource transient (or import) <paramref name="texture"/> got in the last compile (-1 when unused).</summary>
    public int PhysicalOf(GraphTexture texture) => _resources[texture.Id - 1].First < 0 ? -1 : _resources[texture.Id - 1].Physical;

    /// <summary>The physical resource <paramref name="buffer"/> got in the last compile (-1 when unused).</summary>
    public int PhysicalOf(GraphBuffer buffer) => _resources[buffer.Id - 1].First < 0 ? -1 : _resources[buffer.Id - 1].Physical;

    /// <summary>The usage the graph derived for transient <paramref name="texture"/> (plus what its description asked).</summary>
    public TextureUsage UsageOf(GraphTexture texture) => _resources[texture.Id - 1].TextureUsage;

    /// <summary>The usage the graph derived for transient <paramref name="buffer"/>.</summary>
    public BufferUsage UsageOf(GraphBuffer buffer) => _resources[buffer.Id - 1].BufferUsage;

    /// <summary>The load operation pass <paramref name="pass"/> uses for <paramref name="texture"/> after clear folding (Load when it isn't an attachment).</summary>
    public LoadOp LoadOf(int pass, GraphTexture texture)
    {
        var p = _passes[pass];
        for (var i = p.UseStart; i < p.UseStart + p.UseCount; i++)
            if (_uses[i].Resource == texture.Id - 1 && _uses[i].Usage is GraphUsage.ColorAttachment or GraphUsage.DepthAttachment) return _uses[i].Load;
        return LoadOp.Load;
    }

    /// <summary>Whether compute pass <paramref name="pass"/>'s dispatches are ordered (a barrier each on the full tier, a v1 compute pass each on the portable tier).</summary>
    public bool HasDependentDispatches(int pass) => _passes[pass].Dependent;

    /// <summary>The query id of pass <paramref name="pass"/>'s begin timestamp, or -1 when it isn't timed.</summary>
    public int TimestampOf(int pass) => _passes[pass].TimestampBegin;

    /// <summary>The resources (imports and transients) declared since <see cref="Reset"/>; graph ids run from 1 to this.</summary>
    public int ResourceCount => _resources.Count;

    /// <summary>The name of the resource with graph id <paramref name="id"/> (a <see cref="GraphTexture.Id"/> or <see cref="GraphBuffer.Id"/>).</summary>
    public string? ResourceName(int id) => _resources[id - 1].Name;

    /// <summary>
    /// Pass <paramref name="pass"/> as one line: its kind, name, flags and declarations (<c>Usage:resource</c>, in
    /// declaration order), for tests and the frame graph report (allocates; not for the frame loop).
    /// </summary>
    public string DescribePass(int pass)
    {
        var p = _passes[pass];
        var text = new System.Text.StringBuilder();
        text.Append(p.Kind).Append(' ').Append(p.Name);
        if (p.V1Conventions) text.Append(" [v1]");
        if (_compiled && !p.Live) text.Append(" [culled]");
        for (var u = p.UseStart; u < p.UseStart + p.UseCount; u++)
        {
            var use = _uses[u];
            text.Append(u == p.UseStart ? ": " : ", ").Append(use.Usage).Append(':').Append(_resources[use.Resource].Name ?? $"#{use.Resource + 1}");
        }
        return text.ToString();
    }
}

/// <summary>
/// Declares one pass's resources (returned by the graph's <c>Add*</c> methods). Declare a pass completely before adding
/// the next one.
/// </summary>
internal readonly struct GraphPassBuilder
{
    private readonly RenderGraph _graph;
    private readonly int _pass;

    internal GraphPassBuilder(RenderGraph graph, int pass)
    {
        _graph = graph;
        _pass = pass;
    }

    /// <summary>The pass's index in declaration order (for the graph's queries).</summary>
    public int Index => _pass;

    /// <summary>Adds the next colour attachment (render passes), optionally resolved into <paramref name="resolve"/>.</summary>
    public GraphPassBuilder Color(GraphTexture target, LoadOp load = LoadOp.Load, StoreOp store = StoreOp.Store, Color clear = default, GraphTexture resolve = default)
    {
        var index = _graph.ColorCount(_pass);
        _graph.Declare(_pass, target.Id - 1, GraphUsage.ColorAttachment, load, store, clear, slot: index, resolve: resolve.IsValid ? resolve.Id - 1 : -1);
        if (resolve.IsValid) _graph.Declare(_pass, resolve.Id - 1, GraphUsage.Resolve, slot: index);
        return this;
    }

    /// <summary>Sets the depth attachment, tested and written.</summary>
    public GraphPassBuilder Depth(GraphTexture target, LoadOp load = LoadOp.Load, StoreOp store = StoreOp.Store, float clear = 1f)
    {
        _graph.Declare(_pass, target.Id - 1, GraphUsage.DepthAttachment, load, store, clearDepth: clear);
        return this;
    }

    /// <summary>Sets the depth attachment read-only (tested, not written); on the full tier it may also be sampled in the pass.</summary>
    public GraphPassBuilder DepthReadOnly(GraphTexture target)
    {
        _graph.Declare(_pass, target.Id - 1, GraphUsage.DepthRead);
        return this;
    }

    /// <summary>
    /// Attaches <paramref name="rates"/> as the pass's shading-rate image (M23b B4; render passes on a device with
    /// <see cref="GpuFeatures2.VariableRateShading"/>): an <see cref="TextureFormat.R8Uint"/> texture, one texel per
    /// <see cref="GpuCaps2.ShadingRateTexelSize"/>-pixel tile. The graph moves it into the shading-rate layout before the pass.
    /// </summary>
    public GraphPassBuilder ShadingRate(GraphTexture rates)
    {
        _graph.Declare(_pass, rates.Id - 1, GraphUsage.ShadingRateAttachment);
        return this;
    }

    /// <summary>Declares a read of <paramref name="texture"/> (sampled by default; <see cref="GraphUsage.StorageRead"/> or <see cref="GraphUsage.CopySource"/>).</summary>
    public GraphPassBuilder Read(GraphTexture texture, GraphUsage usage = GraphUsage.Sampled)
    {
        _graph.Declare(_pass, texture.Id - 1, _graph.KindOf(_pass) == GraphPassKind.Island ? GraphUsage.IslandRead : usage);
        return this;
    }

    /// <summary>Declares a read of <paramref name="buffer"/> (vertex, index, indirect, uniform or storage).</summary>
    public GraphPassBuilder Read(GraphBuffer buffer, GraphUsage usage)
    {
        _graph.Declare(_pass, buffer.Id - 1, _graph.KindOf(_pass) == GraphPassKind.Island ? GraphUsage.IslandRead : usage);
        return this;
    }

    /// <summary>Declares a storage write of <paramref name="texture"/>'s mip <paramref name="mip"/> at the v1 storage slot <paramref name="slot"/> (compute passes; slots are transitional until A5).</summary>
    public GraphPassBuilder Write(GraphTexture texture, int slot, int mip = 0)
    {
        _graph.Declare(_pass, texture.Id - 1, GraphUsage.StorageWrite, slot: slot, mip: mip);
        return this;
    }

    /// <summary>Declares a storage write of <paramref name="buffer"/> at the v1 storage slot <paramref name="slot"/> (compute passes).</summary>
    public GraphPassBuilder Write(GraphBuffer buffer, int slot)
    {
        _graph.Declare(_pass, buffer.Id - 1, GraphUsage.StorageWrite, slot: slot);
        return this;
    }

    /// <summary>
    /// Declares that the pass builds, refits or compacts into the acceleration structure <paramref name="structure"/>
    /// (<see cref="RenderGraph.ImportAccelerationStructure"/>; compute passes, M23b B1).
    /// </summary>
    public GraphPassBuilder Builds(GraphBuffer structure)
    {
        _graph.Declare(_pass, structure.Id - 1, GraphUsage.AccelerationStructureWrite);
        return this;
    }

    /// <summary>Declares <paramref name="texture"/> as a copy or blit source (copy passes).</summary>
    public GraphPassBuilder CopyFrom(GraphTexture texture)
    {
        _graph.Declare(_pass, texture.Id - 1, GraphUsage.CopySource);
        return this;
    }

    /// <summary>Declares <paramref name="texture"/> as a copy or blit destination (copy passes).</summary>
    public GraphPassBuilder CopyTo(GraphTexture texture)
    {
        _graph.Declare(_pass, texture.Id - 1, GraphUsage.CopyDestination);
        return this;
    }

    /// <summary>A v1 island reads <paramref name="texture"/>.</summary>
    public GraphPassBuilder Reads(GraphTexture texture)
    {
        _graph.Declare(_pass, texture.Id - 1, GraphUsage.IslandRead);
        return this;
    }

    /// <summary>A v1 island reads <paramref name="buffer"/>.</summary>
    public GraphPassBuilder Reads(GraphBuffer buffer)
    {
        _graph.Declare(_pass, buffer.Id - 1, GraphUsage.IslandRead);
        return this;
    }

    /// <summary>A v1 island writes <paramref name="texture"/> (as a whole target, in v1's conventions).</summary>
    public GraphPassBuilder Writes(GraphTexture texture)
    {
        _graph.Declare(_pass, texture.Id - 1, GraphUsage.IslandWrite);
        return this;
    }

    /// <summary>A v1 island writes <paramref name="buffer"/>.</summary>
    public GraphPassBuilder Writes(GraphBuffer buffer)
    {
        _graph.Declare(_pass, buffer.Id - 1, GraphUsage.IslandWrite);
        return this;
    }

    /// <summary>The compute pass's dispatches don't depend on each other: no barrier between them, no split on the portable tier.</summary>
    public GraphPassBuilder IndependentDispatches()
    {
        _graph.SetIndependent(_pass);
        return this;
    }

    /// <summary>
    /// The render pass draws v1 programs in v1's conventions (M23 A6: the frame recorder's replay of v1 work): on the full
    /// tier the device flips the viewport and keeps v1's front faces and standard depth, exactly as its v1 shim draws, so
    /// the pass writes its targets in v1's row order (as an island would) while its barriers still come from the graph.
    /// v2 programs can't draw in it. The portable tier draws every pass this way anyway.
    /// </summary>
    public GraphPassBuilder V1Conventions()
    {
        _graph.SetV1Conventions(_pass);
        return this;
    }

    /// <summary>The pass has effects outside the graph (a readback, a presentation): never culled.</summary>
    public GraphPassBuilder NeverCull()
    {
        _graph.SetNeverCull(_pass);
        return this;
    }
}

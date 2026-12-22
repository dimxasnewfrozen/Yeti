using System.Runtime.CompilerServices;

namespace Yeti.Backend;

/// <summary>
/// The frame skeleton on the render graph (docs/design/native-vulkan.md D6 step 3): the client's v1
/// command list for a frame. Every render pass, compute pass, copy, mipmap generation and readback the renderer records
/// is kept, and at the end of the frame (<see cref="Execute"/>) becomes one graph pass, its reads and writes derived from
/// what it binds: attachments and resolves, sampled textures, storage, vertex, index and indirect buffers, copy sources
/// and destinations. Only the frame's dynamic resources (those some pass writes) are declared: what nothing writes
/// during the frame needs no barrier. The graph then compiles once for the frame and runs on the v2 device.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><b>Full tier (native Vulkan):</b> render passes become graph render passes in v1's conventions
/// (<see cref="GraphPassBuilder.V1Conventions"/>: v1's rectangles and standard depth values, which the device stores
/// reverse-Z) and compute passes graph compute passes, so their barriers and layouts come from
/// the graph, not from the v1 contract's conservative brackets. That includes the window's passes: they draw on the
/// device's back buffer (<see cref="IGpuDevice2.TryGetWindowTargets"/>), a graph resource, top row first like every
/// camera image there (<see cref="GpuConventions.Native"/>). The work outside passes (mipmaps, copies, readbacks) stays
/// v1 islands with derived declarations.</item>
/// <item><b>Portable tier (SDL3, GL, the recording device):</b> every recorded pass is a v1 island, so the v1 device
/// receives exactly the stream it received before. The graph labels and times them only with
/// <see cref="PortableMarkers"/> (the debug report); by default it adds no command.</item>
/// <item><b>Uploads</b> (<see cref="UpdateBuffer"/>, <see cref="UpdateTexture"/>) and transient allocations go straight
/// to the device's list: they are hoisted before the frame's passes on every device anyway, because a frame writes a
/// region at most once, before it is read.</item>
/// <item><b>Timestamps and debug groups</b> between passes run at the start of the next pass. On the full tier the graph's
/// own per-pass labels replace the recorded debug groups, which could otherwise open in one graph pass and close in
/// another.</item>
/// <item><b>Destruction</b> of textures, buffers and shaders while a frame records is held back until it has run
/// (<see cref="DeferredDestroys"/>), because the recorded commands still name them.</item>
/// <item><b>Safety:</b> a frame whose derived graph doesn't compile is replayed straight to the v1 list, in order, and
/// the reason is reported once through <see cref="IGpuDevice.Warning"/>.</item>
/// </list>
/// <para>Uniform blocks keep only the members they set (devices merge set members only), so recording a draw copies a few
/// hundred bytes, not the whole block. A steady frame allocates nothing (rule 7).</para>
/// <para><b>v2 draws:</b> on the full tier a moved feature draws v2 programs inside the recorded v1 passes
/// (<see cref="ICommandListV2"/>): their push constants and heap declarations are recorded too, replayed as encoder calls,
/// and the heap resources some pass of the frame writes (a shadow atlas, light clusters) are declared as the pass's
/// sampled or storage reads, so the graph's barriers cover them.</para>
/// </remarks>
internal sealed class FrameRecorder : ICommandList, ICommandListV2, ITransientMemory
{
    /// <summary>The graph's first timestamp query (clear of the profiler's ids and the native present graph's).</summary>
    public const int TimestampBase = RenderGraph.DefaultTimestampBase + (1 << 13);

    /// <summary>The recorded commands, one per <see cref="ICommandList"/> member.</summary>
    private enum Op : byte
    {
        BeginRender,
        EndRender,
        SetViewport,
        SetScissor,
        ClearRect,
        BindPipeline,
        BindVertexBuffers,
        BindIndexBuffer,
        BindTextures,
        PushUniforms,
        Draw,
        DrawIndexed,
        DrawIndirect,
        DrawIndexedIndirect,
        BindStorage,
        BeginCompute,
        EndCompute,
        BindComputePipeline,
        Dispatch,
        DispatchIndirect,
        GenerateMipmaps,
        CopyTexture,
        Readback,
        Timestamp,
        PushDebugGroup,
        PopDebugGroup,
        PushConstants,
        UseHeap,
        ViewConstants,
        DrawRecord,
        DrawMeshTasks,
        ShadingRate,
        DrawIndexedIndirectCount,
        BuildBottomLevel,
        BuildTopLevel,
    }

    /// <summary>One recorded command. What the fields mean depends on <see cref="Op"/>; larger data sits in the recorder's side lists.</summary>
    private struct Cmd
    {
        public Op Op;
        public int A, B, C, D, E;
        public float F0, F1;
        public uint Handle;
        public ulong Mask;
        public RectI Rect;
        public Color Color;
    }

    /// <summary>What kind of graph pass a segment becomes.</summary>
    private enum SegmentKind : byte
    {
        Render,
        Compute,
        Commands, // work outside passes: mipmaps, copies, readbacks (and the timestamps and groups around them)
    }

    /// <summary>A run of commands that becomes one graph pass.</summary>
    private struct Segment
    {
        public int Start, End; // commands [Start, End)
        public int PrologueStart, PrologueEnd; // light commands before the pass: timestamps, debug groups
        public bool Island;
    }

    /// <summary>A pass body's state: which segment it replays (pooled, so a steady frame allocates nothing).</summary>
    private sealed class PassRef(FrameRecorder owner)
    {
        public readonly FrameRecorder Owner = owner;
        public int Segment;
    }

    private static readonly Action<GraphContext, object?> Body = static (context, state) =>
    {
        var pass = (PassRef)state!;
        pass.Owner.Replay(context, pass.Segment);
    };

    private readonly IGpuDevice2 _device;
    private readonly RenderGraph _graph = new(TimestampBase);
    private ICommandList? _frame;
    private bool _recording, _inPass, _inCompute, _warned;
    private bool _dropGroups; // the full tier's graph labels its passes; v1 groups could straddle them
    private GpuTexture _windowColor, _windowDepth; // the device's back buffer (full tier); null: window passes are islands

    private Cmd[] _cmds = new Cmd[1024];
    private int _cmdCount;
    private BufferSlice[] _slices = new BufferSlice[256];
    private int _sliceCount;
    private TextureBinding[] _textures = new TextureBinding[256];
    private int _textureCount;
    private StorageBinding[] _storage = new StorageBinding[64];
    private int _storageCount;
    private byte[] _bytes = new byte[64 << 10];
    private int _byteCount;
    private readonly List<object?> _objects = [];
    private RenderPassDesc[] _passes = new RenderPassDesc[64];
    private int _passCount;
    private TextureCopy[] _copies = new TextureCopy[16];
    private int _copyCount;
    private HeapUse[] _heapUses = new HeapUse[64];
    private int _heapUseCount;

    private Segment[] _segments = new Segment[64];
    private int _segmentCount;
    private readonly List<PassRef> _refs = [];

    // Graph resources of this frame by handle, and per-pass declaration stamps (no duplicate declarations).
    private readonly Dictionary<uint, GraphTexture> _graphTextures = [];
    private readonly Dictionary<uint, GraphBuffer> _graphBuffers = [];
    private readonly HashSet<uint> _writtenTextures = [];
    private readonly HashSet<uint> _writtenBuffers = [];
    private int[] _declared = new int[256];
    private int[] _declaredUsage = new int[256];
    private int _stamp;

    // Replay: uniform blocks scattered back into a scratch block; the last reflection looked up.
    private byte[] _block = new byte[1024];
    private GpuShader _reflected;
    private ShaderReflection? _reflection;

    /// <summary>Makes the recorder for <paramref name="device"/>'s frames.</summary>
    public FrameRecorder(IGpuDevice2 device) => _device = device;

    /// <summary>The v2 device the frames run on.</summary>
    public IGpuDevice2 Device => _device;

    /// <summary>Whether a frame is being recorded (between <see cref="Begin"/> and <see cref="Execute"/>).</summary>
    public bool Recording => _recording;

    /// <summary>
    /// Replays every frame straight to the v1 list without a graph (the debug switch <c>YETI_DEBUG_NO_FRAME_GRAPH=1</c>
    /// sets it: for A/B comparisons). The stream the device receives is the same as through the graph's portable tier.
    /// </summary>
    public bool Direct { get; set; }

    /// <summary>
    /// Whether the graph labels and times its passes on the portable tier too (default false: GL and SDL3 receive exactly
    /// the commands the renderer recorded). The client turns it on for the debug report
    /// <c>YETI_DEBUG_FRAME_GRAPH</c>. The full tier always labels and times its passes.
    /// </summary>
    public bool PortableMarkers { get; set; }

    /// <summary>The last frame's graph (tests read its passes, declarations and barriers).</summary>
    public RenderGraph Graph => _graph;

    /// <summary>Whether the last frame ran through its graph (false: replayed straight, after a compile failure or with <see cref="Direct"/>).</summary>
    public bool LastFrameUsedGraph { get; private set; }

    /// <summary>The push-constant writes the last frame recorded: one per v2 mesh draw (tests and the debug report).</summary>
    public int LastPushConstants { get; private set; }

    private int _pushConstants;

    /// <summary>Starts recording a frame whose v1 command list is <paramref name="frame"/> (the device's, from <see cref="IGpuDevice.BeginFrame"/>).</summary>
    public void Begin(ICommandList frame)
    {
        _frame = frame;
        _recording = true;
        _inPass = _inCompute = false;
        _cmdCount = _sliceCount = _textureCount = _storageCount = _byteCount = _passCount = _copyCount = _heapUseCount = _pushConstants = 0;
        _objects.Clear();
        DeferredDestroys.Flush(); // anything a failed frame left queued
        DeferredDestroys.Begin(); // recorded commands name their handles until the graph has run
    }

    /// <summary>
    /// Ends the frame's recording and runs it: as one graph (derived declarations, compiled for the device's tier,
    /// executed), or straight to the v1 list when <see cref="Direct"/> or when the graph doesn't compile. Call it inside
    /// the device's frame, before <see cref="IGpuDevice.EndFrame"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">A pass is still open.</exception>
    public void Execute()
    {
        if (!_recording) return;
        _recording = false;
        LastPushConstants = _pushConstants;
        try
        {
            Run(_frame!);
        }
        finally
        {
            DeferredDestroys.Flush(); // what the renderer destroyed while recording, now that nothing names it
        }
    }

    private void Run(ICommandList frame)
    {
        if (_inPass || _inCompute)
        {
            var what = _inPass ? "render" : "compute";
            _inPass = _inCompute = false;
            throw new InvalidOperationException($"The frame ended inside a {what} pass.");
        }
        LastFrameUsedGraph = false;
        _segmentCount = 0;
        if (_cmdCount == 0) return;
        _dropGroups = false;
        if (Direct)
        {
            ReplayRange(frame, 0, _cmdCount);
            return;
        }
        var trailing = Build();
        _graph.PassMarkers = _device.Caps2.IsFull || PortableMarkers;
        if (!_graph.Compile(_device.Caps2))
        {
            Warn("the frame's render graph doesn't compile, so the frame was drawn without it: " + FirstError());
            ReplayRange(frame, 0, _cmdCount);
            return;
        }
        _dropGroups = _device.Caps2.IsFull;
        _graph.Execute(_device);
        LastFrameUsedGraph = true;
        if (trailing < _cmdCount) ReplayRange(frame, trailing, _cmdCount);
        if (_graph.HasErrors) Warn("the frame's render graph reported: " + FirstError());
    }

    private string FirstError()
    {
        foreach (var e in _graph.Errors)
            if (!e.IsWarning) return e.ToString();
        return _graph.Errors.Count > 0 ? _graph.Errors[0].ToString() : "";
    }

    private void Warn(string message)
    {
        if (_device.V1 is RecordingDevice recording) recording.Report(GpuRule.UnsupportedFeature, "Frame recorder: " + message);
        if (_warned) return;
        _warned = true;
        _device.V1.Warning?.Invoke("Frame recorder: " + message);
    }

    /// <summary>
    /// The last frame's graph as text: one line per pass (<see cref="RenderGraph.DescribePass"/>) with its barrier count,
    /// then the GPU time of each timed pass of the most recent completed frame and their sum (full tier, or GL's
    /// timestamps with <see cref="PortableMarkers"/>). For the debug report <c>YETI_DEBUG_FRAME_GRAPH</c>; allocates.
    /// </summary>
    public string Report()
    {
        var text = new System.Text.StringBuilder();
        text.Append(_segmentCount).Append(" passes, ").Append(LastFrameUsedGraph ? "through the graph" : "drawn straight").Append(", ")
            .Append(_graph.AllBarriers.Length).Append(" barriers (").Append(_device.Caps2.Tier).Append(" tier), ")
            .Append(LastPushConstants).AppendLine(" push-constant writes (v2 draws)");
        if (LastFrameUsedGraph)
            for (var i = 0; i < _graph.PassCount; i++)
                text.Append("  ").Append(_graph.DescribePass(i)).Append(" (").Append(_graph.BarriersBefore(i).Length).AppendLine(" barriers before)");
        var timings = new List<(string Pass, double Milliseconds)>();
        if (_graph.ReadTimings(_device.CompletedTimestamps, timings))
        {
            var total = 0.0;
            foreach (var (pass, ms) in timings)
            {
                text.Append("  GPU ").Append(pass).Append(": ").Append(ms.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture)).AppendLine(" ms");
                total += ms;
            }
            text.Append("  GPU total of the timed passes: ").Append(total.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture)).AppendLine(" ms");
        }
        return text.ToString();
    }

    // ------------------------------------------------------------------ building the graph

    /// <summary>Cuts the commands into segments, imports what they use and declares each segment as a pass; returns where the trailing commands start.</summary>
    private int Build()
    {
        _graph.Reset();
        _graphTextures.Clear();
        _graphBuffers.Clear();
        var full = _device.Caps2.IsFull;
        if (!full || !_device.TryGetWindowTargets(out _windowColor, out _windowDepth)) _windowColor = _windowDepth = default;
        FindWrites();
        var cmds = _cmds;
        var i = 0;
        var gapStart = 0;
        var heavy = false;
        while (i < _cmdCount)
        {
            var op = cmds[i].Op;
            if (op is Op.BeginRender or Op.BeginCompute)
            {
                var render = op == Op.BeginRender;
                var end = i + 1;
                while (cmds[end].Op != (render ? Op.EndRender : Op.EndCompute)) end++;
                if (heavy) AddSegment(SegmentKind.Commands, gapStart, i, i, i, island: true);
                var prologue = heavy ? i : gapStart;
                var window = render && _passes[cmds[i].A].IsSwapchain;
                AddSegment(render ? SegmentKind.Render : SegmentKind.Compute, i, end + 1, prologue, i, island: !full || (window && _windowColor.IsNull));
                i = end + 1;
                gapStart = i;
                heavy = false;
                continue;
            }
            if (op is Op.GenerateMipmaps or Op.CopyTexture or Op.Readback) heavy = true;
            i++;
        }
        if (!heavy) return gapStart; // light trailing commands (timestamps, groups) run after the graph
        AddSegment(SegmentKind.Commands, gapStart, _cmdCount, _cmdCount, _cmdCount, island: true);
        return _cmdCount;
    }

    /// <summary>
    /// The textures and buffers the frame's GPU work writes (attachments, resolves, storage writes, copies, mipmaps). Only
    /// these need the graph: a resource nothing writes during the frame rests where its uploads left it (sampled, visible),
    /// so reads of it are left undeclared, which keeps the graph to the frame's dynamic resources.
    /// </summary>
    private void FindWrites()
    {
        _writtenTextures.Clear();
        _writtenBuffers.Clear();
        for (var c = 0; c < _cmdCount; c++)
        {
            ref readonly var cmd = ref _cmds[c];
            switch (cmd.Op)
            {
                case Op.BeginRender:
                {
                    var pass = _passes[cmd.A];
                    if (pass.IsSwapchain && !_windowColor.IsNull)
                    {
                        _writtenTextures.Add(_windowColor.Value);
                        if (!_windowDepth.IsNull) _writtenTextures.Add(_windowDepth.Value);
                        break;
                    }
                    for (var k = 0; k < pass.ColorCount; k++)
                    {
                        var color = pass.Color(k);
                        if (!color.Texture.IsNull) _writtenTextures.Add(color.Texture.Value);
                        if (!color.Resolve.IsNull) _writtenTextures.Add(color.Resolve.Value);
                    }
                    if (!pass.Depth.Texture.IsNull) _writtenTextures.Add(pass.Depth.Texture.Value);
                    break;
                }
                case Op.BeginCompute:
                    foreach (var w in _storage.AsSpan(cmd.B, cmd.C))
                    {
                        if (!w.Texture.IsNull) _writtenTextures.Add(w.Texture.Value);
                        if (!w.Buffer.IsNull) _writtenBuffers.Add(w.Buffer.Value);
                    }
                    break;
                case Op.BuildBottomLevel or Op.BuildTopLevel: // the structure's storage stands for it in the graph
                    _writtenBuffers.Add(_device.StorageOf(new GpuAccelerationStructure(cmd.Handle)).Value);
                    break;
                case Op.UseHeap: // a storage buffer a render pass's shaders write (the meshlet visibility)
                    foreach (var u in _heapUses.AsSpan(cmd.A, cmd.B))
                        if (u.Write && !u.Buffer.IsNull) _writtenBuffers.Add(u.Buffer.Value);
                    break;
                case Op.GenerateMipmaps:
                    _writtenTextures.Add(cmd.Handle);
                    break;
                case Op.CopyTexture:
                    _writtenTextures.Add(_copies[cmd.A].Destination.Value);
                    break;
            }
        }
    }

    // Whether the frame writes the resource. Only those need graph uses (and so barriers): the rest stay readable all frame.
    private bool Dynamic(GpuTexture texture) => !texture.IsNull && _writtenTextures.Contains(texture.Value);

    private bool Dynamic(GpuBuffer buffer) => !buffer.IsNull && _writtenBuffers.Contains(buffer.Value);

    // Turns a run of recorded commands into one graph pass and declares what it reads and writes. An island is replayed
    // through the v1 device, which tracks its own resource states.
    private void AddSegment(SegmentKind kind, int start, int end, int prologueStart, int prologueEnd, bool island)
    {
        if (_segmentCount == _segments.Length) Array.Resize(ref _segments, _segmentCount * 2);
        var index = _segmentCount++;
        _segments[index] = new Segment { Start = start, End = end, PrologueStart = prologueStart, PrologueEnd = prologueEnd, Island = island };
        if (_refs.Count <= index) _refs.Add(new PassRef(this));
        var state = _refs[index];
        state.Segment = index;
        _stamp++;
        var cmds = _cmds;
        if (island)
        {
            var b = _graph.AddIsland(NameOf(kind, start), Body, state);
            if (kind == SegmentKind.Render) DeclareAttachments(b, _passes[cmds[start].A], island: true);
            for (var c = start; c < end; c++) DeclareReads(b, cmds[c], island: true);
            return;
        }
        if (kind == SegmentKind.Render)
        {
            var b = _graph.AddRenderPass(NameOf(kind, start), Body, state).V1Conventions();
            DeclareAttachments(b, _passes[cmds[start].A], island: false);
            _declaringRender = true;
            for (var c = start; c < end; c++) DeclareReads(b, cmds[c], island: false);
            _declaringRender = false;
        }
        else
        {
            var b = _graph.AddComputePass(NameOf(kind, start), Body, state);
            var writes = _storage.AsSpan(cmds[start].B, cmds[start].C);
            foreach (var w in writes)
            {
                if (!w.Texture.IsNull) Declare(b, Texture(w.Texture), GraphUsage.StorageWrite, w.Slot, w.MipLevel);
                else if (!w.Buffer.IsNull) Declare(b, Buffer(w.Buffer), GraphUsage.StorageWrite, w.Slot);
            }
            for (var c = start; c < end; c++) DeclareReads(b, cmds[c], island: false);
        }
    }

    private string NameOf(SegmentKind kind, int start) => kind switch
    {
        SegmentKind.Render => _passes[_cmds[start].A].Name ?? (_passes[_cmds[start].A].IsSwapchain ? "window" : "render pass"),
        SegmentKind.Compute => _objects[_cmds[start].A] as string ?? "compute pass",
        _ => "commands",
    };

    private void DeclareAttachments(GraphPassBuilder b, in RenderPassDesc pass, bool island)
    {
        if (pass.IsSwapchain)
        {
            // The full tier: the device's back buffer, a graph resource; elsewhere the window isn't
            // one, and its passes are islands the device brackets.
            if (island || _windowColor.IsNull) return;
            var c0 = pass.Color0;
            b.Color(new GraphTexture(Texture(_windowColor)), c0.Load, StoreOp.Store, c0.ClearColor);
            if (!_windowDepth.IsNull) b.Depth(new GraphTexture(Texture(_windowDepth)), pass.Depth.Load, pass.Depth.Store, pass.Depth.ClearDepth);
            return;
        }
        for (var k = 0; k < pass.ColorCount; k++)
        {
            var c = pass.Color(k);
            if (c.Texture.IsNull) continue;
            var resolve = c.Store == StoreOp.Resolve && !c.Resolve.IsNull;
            if (island)
            {
                Declare(b, Texture(c.Texture), GraphUsage.IslandWrite);
                if (resolve) Declare(b, Texture(c.Resolve), GraphUsage.IslandWrite);
                continue;
            }
            b.Color(new GraphTexture(Texture(c.Texture)), c.Load, resolve ? StoreOp.Resolve : c.Store == StoreOp.Resolve ? StoreOp.Store : c.Store, c.ClearColor,
                resolve ? new GraphTexture(Texture(c.Resolve)) : default);
        }
        // The shading-rate image, on graph passes of a device with VRS (islands and the portable tier ignore it).
        if (!island && !pass.ShadingRate.IsNull && _device.Caps2.Has(GpuFeatures2.VariableRateShading))
            b.ShadingRate(new GraphTexture(Texture(pass.ShadingRate)));
        var d = pass.Depth;
        if (d.Texture.IsNull) return;
        if (island) Declare(b, Texture(d.Texture), GraphUsage.IslandWrite);
        else b.Depth(new GraphTexture(Texture(d.Texture)), d.Load, d.Store, d.ClearDepth);
    }

    private void DeclareReads(GraphPassBuilder b, in Cmd c, bool island)
    {
        var read = island ? GraphUsage.IslandRead : GraphUsage.Sampled;
        switch (c.Op)
        {
            case Op.BindTextures:
                foreach (var t in _textures.AsSpan(c.A, c.B))
                    if (Dynamic(t.Texture)) Declare(b, Texture(t.Texture), read);
                break;
            case Op.BindStorage:
                foreach (var s in _storage.AsSpan(c.A, c.B))
                {
                    if (Dynamic(s.Texture)) Declare(b, Texture(s.Texture), island ? read : GraphUsage.StorageRead);
                    else if (Dynamic(s.Buffer)) Declare(b, Buffer(s.Buffer), island ? read : GraphUsage.StorageRead);
                }
                break;
            case Op.BindVertexBuffers:
                foreach (var s in _slices.AsSpan(c.B, c.C))
                    if (Dynamic(s.Buffer)) Declare(b, Buffer(s.Buffer), island ? read : GraphUsage.Vertex);
                break;
            case Op.BindIndexBuffer:
                if (Dynamic(_slices[c.B].Buffer)) Declare(b, Buffer(_slices[c.B].Buffer), island ? read : GraphUsage.Index);
                break;
            case Op.DrawIndirect or Op.DrawIndexedIndirect or Op.DispatchIndirect:
                if (Dynamic(_slices[c.B].Buffer)) Declare(b, Buffer(_slices[c.B].Buffer), island ? read : GraphUsage.Indirect);
                break;
            case Op.DrawIndexedIndirectCount: // the commands and their count
                if (Dynamic(_slices[c.B].Buffer)) Declare(b, Buffer(_slices[c.B].Buffer), island ? read : GraphUsage.Indirect);
                if (Dynamic(_slices[c.B + 1].Buffer)) Declare(b, Buffer(_slices[c.B + 1].Buffer), island ? read : GraphUsage.Indirect);
                break;
            case Op.BuildBottomLevel: // the structure written, its geometry buffers read when the frame writes them
            {
                var structure = new GpuAccelerationStructure(c.Handle);
                var storage = _device.StorageOf(structure);
                Declare(b, Buffer(storage), island ? GraphUsage.IslandWrite : GraphUsage.AccelerationStructureWrite);
                foreach (var g in _device.GeometriesOf(structure))
                {
                    if (Dynamic(g.Positions.Buffer)) Declare(b, Buffer(g.Positions.Buffer), island ? read : GraphUsage.AccelerationStructureInput);
                    if (Dynamic(g.Indices.Buffer)) Declare(b, Buffer(g.Indices.Buffer), island ? read : GraphUsage.AccelerationStructureInput);
                }
                break;
            }
            case Op.BuildTopLevel:
                Declare(b, Buffer(_device.StorageOf(new GpuAccelerationStructure(c.Handle))), island ? GraphUsage.IslandWrite : GraphUsage.AccelerationStructureWrite);
                if (Dynamic(_slices[c.B].Buffer)) Declare(b, Buffer(_slices[c.B].Buffer), island ? read : GraphUsage.AccelerationStructureInput);
                break;
            case Op.UseHeap: // what v2 draws read through the heap
                foreach (var u in _heapUses.AsSpan(c.A, c.B))
                {
                    if (u.IsStructure) // a top level ray queries trace, when the frame builds it
                    {
                        var storage = _device.StorageOf(u.Structure);
                        if (Dynamic(storage)) Declare(b, Buffer(storage), island ? read : GraphUsage.AccelerationStructureRead);
                    }
                    else if (u.IsTexture)
                    {
                        // A storage-only texture (the fog volume) is read with imageLoad: a storage read, in the general layout.
                        if (Dynamic(u.Texture))
                            Declare(b, Texture(u.Texture), island || (_device.V1.Describe(u.Texture).Usage & TextureUsage.Sampled) != 0 ? read : GraphUsage.StorageRead);
                    }
                    else if (u.Write && !island && _declaringRender) Declare(b, Buffer(u.Buffer), GraphUsage.StorageWrite);
                    else if (Dynamic(u.Buffer)) Declare(b, Buffer(u.Buffer), island ? (u.Write ? GraphUsage.IslandWrite : read) : GraphUsage.StorageRead);
                }
                break;
            case Op.BeginCompute when island:
                foreach (var w in _storage.AsSpan(c.B, c.C))
                {
                    if (!w.Texture.IsNull) Declare(b, Texture(w.Texture), GraphUsage.IslandWrite);
                    else if (!w.Buffer.IsNull) Declare(b, Buffer(w.Buffer), GraphUsage.IslandWrite);
                }
                break;
            case Op.GenerateMipmaps:
                Declare(b, Texture(new GpuTexture(c.Handle)), GraphUsage.IslandWrite);
                break;
            case Op.CopyTexture:
                if (Dynamic(_copies[c.A].Source)) Declare(b, Texture(_copies[c.A].Source), GraphUsage.IslandRead);
                Declare(b, Texture(_copies[c.A].Destination), GraphUsage.IslandWrite);
                break;
            case Op.Readback when c.Handle == 0 && !_windowColor.IsNull: // the window's (the back buffer is a graph resource)
                Declare(b, Texture(_windowColor), GraphUsage.IslandRead);
                break;
            case Op.Readback when Dynamic(new GpuTexture(c.Handle)):
                Declare(b, Texture(new GpuTexture(c.Handle)), GraphUsage.IslandRead);
                break;
        }
    }

    /// <summary>Declares one use of a resource in the pass being declared, once per usage (a storage-written texture isn't also declared sampled).</summary>
    private void Declare(GraphPassBuilder b, int id, GraphUsage usage, int slot = 0, int mip = 0)
    {
        if (id >= _declared.Length)
        {
            Array.Resize(ref _declared, Math.Max(id + 1, _declared.Length * 2));
            Array.Resize(ref _declaredUsage, _declared.Length);
        }
        if (_declared[id] != _stamp)
        {
            _declared[id] = _stamp;
            _declaredUsage[id] = 0;
        }
        var bit = 1 << (int)usage;
        var mask = _declaredUsage[id];
        if (usage != GraphUsage.StorageWrite && (mask & bit) != 0) return;
        // A compute pass that writes a texture's mip and samples another of its mips: the write covers it.
        if (usage is GraphUsage.Sampled or GraphUsage.StorageRead && (mask & (1 << (int)GraphUsage.StorageWrite)) != 0) return;
        _declaredUsage[id] = mask | bit;
        var isBuffer = _isBuffer[id];
        switch (usage)
        {
            case GraphUsage.IslandRead:
                if (isBuffer) b.Reads(new GraphBuffer(id));
                else b.Reads(new GraphTexture(id));
                break;
            case GraphUsage.IslandWrite:
                if (isBuffer) b.Writes(new GraphBuffer(id));
                else b.Writes(new GraphTexture(id));
                break;
            case GraphUsage.StorageWrite:
                if (isBuffer) b.Write(new GraphBuffer(id), slot);
                else b.Write(new GraphTexture(id), slot, mip);
                break;
            default:
                if (isBuffer) b.Read(new GraphBuffer(id), usage);
                else b.Read(new GraphTexture(id), usage);
                break;
        }
    }

    private bool[] _isBuffer = new bool[256];
    private bool _declaringRender; // a full-tier render segment's reads are being declared (its UseHeap writes become storage writes)

    private void Remember(int id, bool buffer)
    {
        if (id >= _isBuffer.Length) Array.Resize(ref _isBuffer, Math.Max(id + 1, _isBuffer.Length * 2));
        _isBuffer[id] = buffer;
    }

    /// <summary>The graph id (resource index + 1) of a texture, imported on first use this frame.</summary>
    private int Texture(GpuTexture texture)
    {
        if (_graphTextures.TryGetValue(texture.Value, out var t)) return t.Id;
        t = _graph.Import(texture, _device.V1.Describe(texture));
        _graphTextures.Add(texture.Value, t);
        Remember(t.Id, buffer: false);
        return t.Id;
    }

    /// <summary>The graph id of a buffer, imported on first use this frame.</summary>
    private int Buffer(GpuBuffer buffer)
    {
        if (_graphBuffers.TryGetValue(buffer.Value, out var b)) return b.Id;
        b = _graph.Import(buffer, new BufferDesc(1, BufferUsage.None));
        _graphBuffers.Add(buffer.Value, b);
        Remember(b.Id, buffer: true);
        return b.Id;
    }

    // ------------------------------------------------------------------ replay

    private void Replay(GraphContext context, int segment)
    {
        var s = _segments[segment];
        if (s.Island)
        {
            var list = context.Island;
            ReplayRange(list, s.PrologueStart, s.PrologueEnd);
            ReplayRange(list, s.Start, s.End);
            return;
        }
        // A v2 pass of the full tier: the timestamps before it run inside it (the graph labels the pass itself).
        var frame = _frame!;
        for (var c = s.PrologueStart; c < s.PrologueEnd; c++)
            if (_cmds[c].Op == Op.Timestamp) frame.Timestamp(_cmds[c].A);
        var encoder = context.Encoder;
        for (var c = s.Start + 1; c < s.End - 1; c++) ReplayInPass(encoder, frame, _cmds[c]);
    }

    /// <summary>Replays commands to a v1 list, as they were recorded (passes begun and ended, work outside passes in place).</summary>
    private void ReplayRange(ICommandList list, int start, int end)
    {
        for (var c = start; c < end; c++)
        {
            ref readonly var cmd = ref _cmds[c];
            switch (cmd.Op)
            {
                case Op.BeginRender: list.BeginRenderPass(_passes[cmd.A]); break;
                case Op.EndRender: list.EndRenderPass(); break;
                case Op.BeginCompute: list.BeginComputePass(_storage.AsSpan(cmd.B, cmd.C), _objects[cmd.A] as string); break;
                case Op.EndCompute: list.EndComputePass(); break;
                case Op.GenerateMipmaps: list.GenerateMipmaps(new GpuTexture(cmd.Handle)); break;
                case Op.CopyTexture: list.CopyTexture(_copies[cmd.A]); break;
                case Op.Readback: list.Readback(new GpuTexture(cmd.Handle), (Action<ImageData>)_objects[cmd.A]!); break;
                case Op.Timestamp: list.Timestamp(cmd.A); break;
                case Op.PushDebugGroup when !_dropGroups: list.PushDebugGroup((string)_objects[cmd.A]!); break;
                case Op.PopDebugGroup when !_dropGroups: list.PopDebugGroup(); break;
                case Op.SetViewport: list.SetViewport(cmd.Rect, cmd.F0, cmd.F1); break;
                case Op.SetScissor: list.SetScissor(cmd.A != 0 ? cmd.Rect : null); break;
                case Op.ClearRect: list.ClearRect(cmd.Rect, (cmd.A & 1) != 0 ? cmd.Color : null, (cmd.A & 2) != 0 ? cmd.F0 : null); break;
                case Op.BindPipeline: list.BindPipeline(new GpuPipeline(cmd.Handle)); break;
                case Op.BindVertexBuffers: list.BindVertexBuffers(cmd.A, _slices.AsSpan(cmd.B, cmd.C)); break;
                case Op.BindIndexBuffer: list.BindIndexBuffer(_slices[cmd.B], (IndexFormat)cmd.A); break;
                case Op.BindTextures: list.BindTextures(_textures.AsSpan(cmd.A, cmd.B)); break;
                case Op.PushUniforms: list.PushUniforms(Block(cmd)); break;
                case Op.Draw: list.Draw(cmd.A, cmd.B, cmd.C, cmd.D); break;
                case Op.DrawIndexed: list.DrawIndexed(cmd.A, cmd.B, cmd.C, cmd.D, cmd.E); break;
                case Op.DrawIndirect: list.DrawIndirect(_slices[cmd.B], cmd.A); break;
                case Op.DrawIndexedIndirect: list.DrawIndexedIndirect(_slices[cmd.B], cmd.A); break;
                case Op.BindStorage: list.BindStorage(_storage.AsSpan(cmd.A, cmd.B)); break;
                case Op.BindComputePipeline: list.BindComputePipeline(new GpuComputePipeline(cmd.Handle)); break;
                case Op.Dispatch: list.Dispatch(cmd.A, cmd.B, cmd.C); break;
                case Op.DispatchIndirect: list.DispatchIndirect(_slices[cmd.B]); break;
                case Op.PushConstants: V2Of(list).PushConstants(_bytes.AsSpan(cmd.B, cmd.C), cmd.A); break;
                case Op.UseHeap: V2Of(list).UseHeap(_heapUses.AsSpan(cmd.A, cmd.B)); break;
                case Op.ViewConstants: V2Of(list).SetViewConstants(_bytes.AsSpan(cmd.B, cmd.C)); break;
                case Op.DrawRecord: V2Of(list).SetDrawRecord(_slices[cmd.B]); break;
                case Op.DrawMeshTasks: V2Of(list).DrawMeshTasks(cmd.A, cmd.B, cmd.C); break;
                case Op.ShadingRate: V2Of(list).SetShadingRate((ShadingRate)cmd.A, (ShadingRateCombiner)cmd.B); break;
                case Op.DrawIndexedIndirectCount: V2Of(list).DrawIndexedIndirectCount(_slices[cmd.B], _slices[cmd.B + 1], cmd.A); break;
                case Op.BuildBottomLevel: V2Of(list).BuildBottomLevel(new GpuAccelerationStructure(cmd.Handle), cmd.A != 0); break;
                case Op.BuildTopLevel: V2Of(list).BuildTopLevel(new GpuAccelerationStructure(cmd.Handle), _slices[cmd.B], cmd.C, cmd.A != 0); break;
            }
        }
    }

    /// <summary>The v2 commands of a v1 list v2 draws were recorded for (the full tier's device, when a frame is drawn straight).</summary>
    private static ICommandListV2 V2Of(ICommandList list) => list as ICommandListV2
        ?? throw new InvalidOperationException("v2 draws were recorded, but the list they replay to can't draw v2 programs (ICommandListV2).");

    /// <summary>Replays one command inside a graph pass of the full tier (the graph begun and will end the pass).</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void ReplayInPass(ICommandEncoder e, ICommandList frame, in Cmd cmd)
    {
        switch (cmd.Op)
        {
            case Op.SetViewport: e.SetViewport(cmd.Rect, cmd.F0, cmd.F1); break;
            case Op.SetScissor: e.SetScissor(cmd.A != 0 ? cmd.Rect : null); break;
            case Op.ClearRect: e.ClearRect(cmd.Rect, (cmd.A & 1) != 0 ? cmd.Color : null, (cmd.A & 2) != 0 ? cmd.F0 : null); break;
            case Op.BindPipeline: e.BindPipeline(new GpuPipeline(cmd.Handle)); break;
            case Op.BindVertexBuffers: e.BindVertexBuffers(cmd.A, _slices.AsSpan(cmd.B, cmd.C)); break;
            case Op.BindIndexBuffer: e.BindIndexBuffer(_slices[cmd.B], (IndexFormat)cmd.A); break;
            case Op.BindTextures: e.BindTextures(_textures.AsSpan(cmd.A, cmd.B)); break;
            case Op.PushUniforms: e.PushUniforms(Block(cmd)); break;
            case Op.Draw: e.Draw(cmd.A, cmd.B, cmd.C, cmd.D); break;
            case Op.DrawIndexed: e.DrawIndexed(cmd.A, cmd.B, cmd.C, cmd.D, cmd.E); break;
            case Op.DrawIndirect: e.DrawIndirect(_slices[cmd.B], cmd.A); break;
            case Op.DrawIndexedIndirect: e.DrawIndexedIndirect(_slices[cmd.B], cmd.A); break;
            case Op.BindStorage: e.BindStorage(_storage.AsSpan(cmd.A, cmd.B)); break;
            case Op.BindComputePipeline: e.BindComputePipeline(new GpuComputePipeline(cmd.Handle)); break;
            case Op.Dispatch: e.Dispatch(cmd.A, cmd.B, cmd.C); break;
            case Op.DispatchIndirect: e.DispatchIndirect(_slices[cmd.B]); break;
            case Op.PushConstants: e.PushConstants(_bytes.AsSpan(cmd.B, cmd.C), cmd.A); break;
            case Op.UseHeap: e.UseHeap(_heapUses.AsSpan(cmd.A, cmd.B)); break;
            case Op.ViewConstants: e.SetViewConstants(_bytes.AsSpan(cmd.B, cmd.C)); break;
            case Op.DrawRecord: e.SetDrawRecord(_slices[cmd.B]); break;
            case Op.DrawMeshTasks: e.DrawMeshTasks(cmd.A, cmd.B, cmd.C); break;
            case Op.ShadingRate: e.SetShadingRate((ShadingRate)cmd.A, (ShadingRateCombiner)cmd.B); break;
            case Op.DrawIndexedIndirectCount: e.DrawIndexedIndirectCount(_slices[cmd.B], _slices[cmd.B + 1], cmd.A); break;
            case Op.BuildBottomLevel: e.BuildBottomLevel(new GpuAccelerationStructure(cmd.Handle), cmd.A != 0); break;
            case Op.BuildTopLevel: e.BuildTopLevel(new GpuAccelerationStructure(cmd.Handle), _slices[cmd.B], cmd.C, cmd.A != 0); break;
            case Op.Timestamp: frame.Timestamp(cmd.A); break;
        }
    }

    /// <summary>A recorded uniform block: its set members scattered back into a block of the program's size.</summary>
    private UniformBlock Block(in Cmd cmd)
    {
        var shader = new GpuShader(cmd.Handle);
        var reflection = Reflection(shader);
        if (_block.Length < reflection.BlockSize) _block = new byte[Math.Max(reflection.BlockSize, _block.Length * 2)];
        var block = _block.AsSpan(0, reflection.BlockSize);
        var high = cmd.A != 0;
        var offset = cmd.B;
        var members = reflection.Members;
        for (var i = 0; i < members.Count; i++)
        {
            if (!(i < 64 ? (cmd.Mask & (1UL << i)) != 0 : high)) continue;
            var m = members[i];
            _bytes.AsSpan(offset, m.Size).CopyTo(block.Slice(m.Offset, m.Size));
            offset += m.Size;
        }
        return new UniformBlock(shader, block, cmd.Mask, high);
    }

    private ShaderReflection Reflection(GpuShader shader)
    {
        if (_reflection == null || shader != _reflected)
        {
            _reflection = _device.V1.Reflect(shader);
            _reflected = shader;
        }
        return _reflection;
    }

    // ------------------------------------------------------------------ recording (ICommandList)

    private ref Cmd Add(Op op)
    {
        if (!_recording) throw new InvalidOperationException("The frame recorder isn't recording a frame.");
        if (_cmdCount == _cmds.Length) Array.Resize(ref _cmds, _cmdCount * 2);
        ref var cmd = ref _cmds[_cmdCount++];
        cmd = default;
        cmd.Op = op;
        return ref cmd;
    }

    private int AddObject(object? value)
    {
        _objects.Add(value);
        return _objects.Count - 1;
    }

    private int AddSlices(ReadOnlySpan<BufferSlice> slices)
    {
        if (_sliceCount + slices.Length > _slices.Length) Array.Resize(ref _slices, Math.Max(_sliceCount + slices.Length, _slices.Length * 2));
        slices.CopyTo(_slices.AsSpan(_sliceCount));
        var start = _sliceCount;
        _sliceCount += slices.Length;
        return start;
    }

    private void RequirePass(string what)
    {
        if (!_inPass) throw new InvalidOperationException($"{what} outside a render pass.");
    }

    private void RequirePassOrCompute(string what)
    {
        if (!_inPass && !_inCompute) throw new InvalidOperationException($"{what} outside a render or compute pass.");
    }

    private void RequireOutsidePass(string what)
    {
        if (_inPass || _inCompute) throw new InvalidOperationException($"{what} inside a pass.");
    }

    /// <inheritdoc />
    /// <remarks>Straight to the device's list: uploads are hoisted before the frame's passes.</remarks>
    public void UpdateBuffer(GpuBuffer buffer, int offset, ReadOnlySpan<byte> data)
    {
        RequireOutsidePass("UpdateBuffer");
        _frame!.UpdateBuffer(buffer, offset, data);
    }

    /// <inheritdoc />
    /// <remarks>Straight to the device's list: uploads are hoisted before the frame's passes.</remarks>
    public void UpdateTexture(GpuTexture texture, in TextureRegion region, ReadOnlySpan<byte> pixels)
    {
        RequireOutsidePass("UpdateTexture");
        _frame!.UpdateTexture(texture, region, pixels);
    }

    /// <inheritdoc />
    public void GenerateMipmaps(GpuTexture texture)
    {
        RequireOutsidePass("GenerateMipmaps");
        Add(Op.GenerateMipmaps).Handle = texture.Value;
    }

    /// <inheritdoc />
    public void CopyTexture(in TextureCopy copy)
    {
        RequireOutsidePass("CopyTexture");
        if (_copyCount == _copies.Length) Array.Resize(ref _copies, _copyCount * 2);
        _copies[_copyCount] = copy;
        Add(Op.CopyTexture).A = _copyCount++;
    }

    /// <inheritdoc />
    /// <remarks>Straight from the device's ring: the span is filled now and read when the pass replays.</remarks>
    public BufferSlice Transient(int bytes, BufferUsage usage, out Span<byte> data) => _frame!.Transient(bytes, usage, out data);

    /// <inheritdoc />
    public void BeginRenderPass(in RenderPassDesc pass)
    {
        if (_inPass || _inCompute) throw new InvalidOperationException("BeginRenderPass inside a pass.");
        if (_passCount == _passes.Length) Array.Resize(ref _passes, _passCount * 2);
        _passes[_passCount] = pass;
        Add(Op.BeginRender).A = _passCount++;
        _inPass = true;
    }

    /// <inheritdoc />
    public void EndRenderPass()
    {
        RequirePass("EndRenderPass");
        Add(Op.EndRender);
        _inPass = false;
    }

    /// <inheritdoc />
    public void SetViewport(in RectI viewport, float minDepth = 0, float maxDepth = 1)
    {
        ref var cmd = ref Add(Op.SetViewport);
        cmd.Rect = viewport;
        cmd.F0 = minDepth;
        cmd.F1 = maxDepth;
    }

    /// <inheritdoc />
    public void SetScissor(in RectI? scissor)
    {
        ref var cmd = ref Add(Op.SetScissor);
        cmd.A = scissor.HasValue ? 1 : 0;
        cmd.Rect = scissor.GetValueOrDefault();
    }

    /// <inheritdoc />
    public void ClearRect(in RectI rect, Color? color, float? depth)
    {
        RequirePass("ClearRect");
        ref var cmd = ref Add(Op.ClearRect);
        cmd.Rect = rect;
        cmd.A = (color.HasValue ? 1 : 0) | (depth.HasValue ? 2 : 0);
        cmd.Color = color.GetValueOrDefault();
        cmd.F0 = depth.GetValueOrDefault();
    }

    /// <inheritdoc />
    public void BindPipeline(GpuPipeline pipeline) => Add(Op.BindPipeline).Handle = pipeline.Value;

    /// <inheritdoc />
    public void BindVertexBuffers(int firstSlot, ReadOnlySpan<BufferSlice> buffers)
    {
        var start = AddSlices(buffers);
        ref var cmd = ref Add(Op.BindVertexBuffers);
        (cmd.A, cmd.B, cmd.C) = (firstSlot, start, buffers.Length);
    }

    /// <inheritdoc />
    public void BindIndexBuffer(BufferSlice buffer, IndexFormat format)
    {
        var start = AddSlices([buffer]);
        ref var cmd = ref Add(Op.BindIndexBuffer);
        (cmd.A, cmd.B) = ((int)format, start);
    }

    /// <inheritdoc />
    public void BindTextures(ReadOnlySpan<TextureBinding> textures)
    {
        if (_textureCount + textures.Length > _textures.Length) Array.Resize(ref _textures, Math.Max(_textureCount + textures.Length, _textures.Length * 2));
        textures.CopyTo(_textures.AsSpan(_textureCount));
        ref var cmd = ref Add(Op.BindTextures);
        (cmd.A, cmd.B) = (_textureCount, textures.Length);
        _textureCount += textures.Length;
    }

    /// <inheritdoc />
    /// <remarks>Keeps the set members' bytes only (every device merges set members), packed in member order.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void PushUniforms(UniformBlock block)
    {
        var reflection = Reflection(block.Shader);
        var members = reflection.Members;
        var start = _byteCount;
        for (var i = 0; i < members.Count; i++)
        {
            if (!block.IsSet(i)) continue;
            var m = members[i];
            if (_byteCount + m.Size > _bytes.Length) Array.Resize(ref _bytes, Math.Max(_byteCount + m.Size, _bytes.Length * 2));
            block.Data.Slice(m.Offset, m.Size).CopyTo(_bytes.AsSpan(_byteCount));
            _byteCount += m.Size;
        }
        ref var cmd = ref Add(Op.PushUniforms);
        cmd.Handle = block.Shader.Value;
        cmd.Mask = block.Dirty;
        cmd.A = block.DirtyHigh ? 1 : 0;
        cmd.B = start;
    }

    /// <inheritdoc />
    public void Draw(int vertexCount, int instanceCount = 1, int firstVertex = 0, int firstInstance = 0)
    {
        ref var cmd = ref Add(Op.Draw);
        (cmd.A, cmd.B, cmd.C, cmd.D) = (vertexCount, instanceCount, firstVertex, firstInstance);
    }

    /// <inheritdoc />
    public void DrawIndexed(int indexCount, int instanceCount = 1, int firstIndex = 0, int baseVertex = 0, int firstInstance = 0)
    {
        ref var cmd = ref Add(Op.DrawIndexed);
        (cmd.A, cmd.B, cmd.C, cmd.D, cmd.E) = (indexCount, instanceCount, firstIndex, baseVertex, firstInstance);
    }

    /// <inheritdoc />
    public void DrawIndirect(BufferSlice args, int drawCount = 1)
    {
        var start = AddSlices([args]);
        ref var cmd = ref Add(Op.DrawIndirect);
        (cmd.A, cmd.B) = (drawCount, start);
    }

    /// <inheritdoc />
    public void DrawIndexedIndirect(BufferSlice args, int drawCount = 1)
    {
        var start = AddSlices([args]);
        ref var cmd = ref Add(Op.DrawIndexedIndirect);
        (cmd.A, cmd.B) = (drawCount, start);
    }

    /// <inheritdoc />
    /// <remarks>Replayed as the encoder's (or the native list's) mesh-shader draw.</remarks>
    public void DrawMeshTasks(int groupsX, int groupsY = 1, int groupsZ = 1)
    {
        RequirePass("DrawMeshTasks");
        if (!_device.Caps2.Has(GpuFeatures2.MeshShaders)) throw new NotSupportedException("DrawMeshTasks needs GpuFeatures2.MeshShaders.");
        ref var cmd = ref Add(Op.DrawMeshTasks);
        (cmd.A, cmd.B, cmd.C) = (groupsX, groupsY, groupsZ);
    }

    /// <inheritdoc />
    /// <remarks>Recorded only on a device with VRS (elsewhere nothing: the rate is the pass's default there).</remarks>
    public void SetShadingRate(ShadingRate rate, ShadingRateCombiner combiner = ShadingRateCombiner.Max)
    {
        RequirePass("SetShadingRate");
        if (!_device.Caps2.Has(GpuFeatures2.VariableRateShading)) return;
        ref var cmd = ref Add(Op.ShadingRate);
        (cmd.A, cmd.B) = ((int)rate, (int)combiner);
    }

    /// <inheritdoc />
    /// <remarks>Both slices are declared indirect reads of the pass when a pass of the frame writes them.</remarks>
    public void DrawIndexedIndirectCount(BufferSlice args, BufferSlice count, int maxDraws)
    {
        RequirePass("DrawIndexedIndirectCount");
        if (!_device.Caps2.Has(GpuFeatures2.DrawIndirectCount)) throw new NotSupportedException("DrawIndexedIndirectCount needs GpuFeatures2.DrawIndirectCount.");
        var start = AddSlices([args, count]);
        ref var cmd = ref Add(Op.DrawIndexedIndirectCount);
        (cmd.A, cmd.B) = (maxDraws, start);
    }

    private int AddStorage(ReadOnlySpan<StorageBinding> storage)
    {
        if (_storageCount + storage.Length > _storage.Length) Array.Resize(ref _storage, Math.Max(_storageCount + storage.Length, _storage.Length * 2));
        storage.CopyTo(_storage.AsSpan(_storageCount));
        var start = _storageCount;
        _storageCount += storage.Length;
        return start;
    }

    /// <inheritdoc />
    public void BindStorage(ReadOnlySpan<StorageBinding> storage)
    {
        var start = AddStorage(storage);
        ref var cmd = ref Add(Op.BindStorage);
        (cmd.A, cmd.B) = (start, storage.Length);
    }

    /// <inheritdoc />
    public void BeginComputePass(ReadOnlySpan<StorageBinding> writes, string? name = null)
    {
        if (_inPass || _inCompute) throw new InvalidOperationException("BeginComputePass inside a pass.");
        var start = AddStorage(writes);
        var nameIndex = AddObject(name);
        ref var cmd = ref Add(Op.BeginCompute);
        (cmd.A, cmd.B, cmd.C) = (nameIndex, start, writes.Length);
        _inCompute = true;
    }

    /// <inheritdoc />
    public void EndComputePass()
    {
        if (!_inCompute) throw new InvalidOperationException("EndComputePass outside a compute pass.");
        Add(Op.EndCompute);
        _inCompute = false;
    }

    /// <inheritdoc />
    public void BindComputePipeline(GpuComputePipeline pipeline) => Add(Op.BindComputePipeline).Handle = pipeline.Value;

    /// <inheritdoc />
    public void Dispatch(int groupsX, int groupsY = 1, int groupsZ = 1)
    {
        ref var cmd = ref Add(Op.Dispatch);
        (cmd.A, cmd.B, cmd.C) = (groupsX, groupsY, groupsZ);
    }

    /// <inheritdoc />
    public void DispatchIndirect(BufferSlice args)
    {
        var start = AddSlices([args]);
        Add(Op.DispatchIndirect).B = start;
    }

    /// <inheritdoc />
    public void Readback(GpuTexture source, Action<ImageData> done)
    {
        RequireOutsidePass("Readback");
        ArgumentNullException.ThrowIfNull(done);
        var index = AddObject(done);
        ref var cmd = ref Add(Op.Readback);
        cmd.Handle = source.Value;
        cmd.A = index;
    }

    /// <inheritdoc />
    public void Timestamp(int query) => Add(Op.Timestamp).A = query;

    /// <inheritdoc />
    public void PushDebugGroup(string name)
    {
        var index = AddObject(name);
        Add(Op.PushDebugGroup).A = index;
    }

    /// <inheritdoc />
    public void PopDebugGroup() => Add(Op.PopDebugGroup);

    // ------------------------------------------------------------------ v2 draws

    /// <inheritdoc />
    /// <remarks>On the full tier: the graph's passes replay v2 draws as encoder calls.</remarks>
    public bool DrawsV2 => _device.Caps2.IsFull;

    /// <inheritdoc />
    public IGpuDevice2 Device2 => _device;

    /// <inheritdoc />
    /// <remarks>Kept with the frame's bytes; replayed into the pass's encoder.</remarks>
    public void PushConstants(ReadOnlySpan<byte> data, int offset = 0)
    {
        RequirePassOrCompute("PushConstants"); // v2 kernels in compute passes too
        if (offset < 0 || offset % 4 != 0 || offset + data.Length > Backend.PushConstants.Bytes)
            throw new ArgumentOutOfRangeException(nameof(offset), $"Push constants {offset}..{offset + data.Length}: at most {Backend.PushConstants.Bytes} bytes, from a multiple of 4.");
        if (_byteCount + data.Length > _bytes.Length) Array.Resize(ref _bytes, Math.Max(_byteCount + data.Length, _bytes.Length * 2));
        data.CopyTo(_bytes.AsSpan(_byteCount));
        ref var cmd = ref Add(Op.PushConstants);
        (cmd.A, cmd.B, cmd.C) = (offset, _byteCount, data.Length);
        _byteCount += data.Length;
        _pushConstants++;
    }

    /// <inheritdoc />
    /// <remarks>The resources some pass of the frame writes become the pass's declared reads (sampled textures, storage buffers).</remarks>
    public void UseHeap(ReadOnlySpan<HeapUse> uses)
    {
        RequirePassOrCompute("UseHeap"); // v2 kernels in compute passes too
        if (_heapUseCount + uses.Length > _heapUses.Length) Array.Resize(ref _heapUses, Math.Max(_heapUseCount + uses.Length, _heapUses.Length * 2));
        uses.CopyTo(_heapUses.AsSpan(_heapUseCount));
        ref var cmd = ref Add(Op.UseHeap);
        (cmd.A, cmd.B) = (_heapUseCount, uses.Length);
        _heapUseCount += uses.Length;
    }

    /// <inheritdoc />
    /// <remarks>Kept with the frame's bytes; replayed into the pass's encoder.</remarks>
    public void SetViewConstants(ReadOnlySpan<byte> data)
    {
        RequirePass("SetViewConstants");
        if (data.Length > ICommandEncoder.ViewConstantsBytes)
            throw new ArgumentOutOfRangeException(nameof(data), $"View constants of {data.Length} bytes: at most {ICommandEncoder.ViewConstantsBytes}.");
        if (_byteCount + data.Length > _bytes.Length) Array.Resize(ref _bytes, Math.Max(_byteCount + data.Length, _bytes.Length * 2));
        data.CopyTo(_bytes.AsSpan(_byteCount));
        ref var cmd = ref Add(Op.ViewConstants);
        (cmd.B, cmd.C) = (_byteCount, data.Length);
        _byteCount += data.Length;
    }

    /// <inheritdoc />
    /// <remarks>Replayed into the pass's encoder.</remarks>
    public void SetDrawRecord(BufferSlice record)
    {
        RequirePass("SetDrawRecord");
        var start = AddSlices([record]);
        Add(Op.DrawRecord).B = start;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Declared an <see cref="GraphUsage.AccelerationStructureWrite"/> of the compute pass (the structure's storage,
    /// <see cref="IGpuDevice2.StorageOf"/>), with its geometry buffers as <see cref="GraphUsage.AccelerationStructureInput"/>
    /// when a pass of the frame writes them (a skinning kernel's output).
    /// </remarks>
    public void BuildBottomLevel(GpuAccelerationStructure structure, bool update = false)
    {
        RequireStructureWork("BuildBottomLevel", structure);
        ref var cmd = ref Add(Op.BuildBottomLevel);
        cmd.Handle = structure.Value;
        cmd.A = update ? 1 : 0;
    }

    /// <inheritdoc />
    /// <remarks>As <see cref="BuildBottomLevel"/>; the instances are an input when a pass of the frame writes them.</remarks>
    public void BuildTopLevel(GpuAccelerationStructure structure, BufferSlice instances, int count, bool update = false)
    {
        RequireStructureWork("BuildTopLevel", structure);
        if (count < 0 || (long)count * AccelerationStructureInstance.Size > instances.Size)
            throw new ArgumentOutOfRangeException(nameof(count), $"BuildTopLevel: {count} instances in a {instances.Size}-byte slice.");
        var start = AddSlices([instances]);
        ref var cmd = ref Add(Op.BuildTopLevel);
        cmd.Handle = structure.Value;
        cmd.A = update ? 1 : 0;
        (cmd.B, cmd.C) = (start, count);
    }

    /// <summary>
    /// The recording checks of acceleration-structure work (the contract's validation on every device, the
    /// recording device included): inside a compute pass, on a device with <see cref="GpuFeatures2.RayQuery"/>, a structure
    /// handle the device knows.
    /// </summary>
    private void RequireStructureWork(string what, GpuAccelerationStructure structure)
    {
        if (!_inCompute) throw new InvalidOperationException($"{what} outside a compute pass (acceleration structures build outside render passes).");
        if (!_device.Caps2.Has(GpuFeatures2.RayQuery))
        {
            if (_device.V1 is RecordingDevice recording) recording.Report(GpuRule.UnsupportedFeature, $"Frame recorder: {what} on a device without acceleration structures.");
            throw new NotSupportedException($"{what} needs GpuFeatures2.RayQuery (the full tier on a GPU with acceleration structures).");
        }
        if (structure.IsNull || _device.StorageOf(structure).IsNull) throw new ArgumentException($"{what}: a null or destroyed acceleration structure.", nameof(structure));
    }

    /// <inheritdoc />
    /// <remarks>The frame's list's memory: transient allocations go straight to it.</remarks>
    public Span<byte> TransientData(BufferSlice slice) => _frame is ITransientMemory memory
        ? memory.TransientData(slice)
        : throw new InvalidOperationException("The frame's command list doesn't give its transient memory back.");
}

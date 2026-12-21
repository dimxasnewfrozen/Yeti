using System.Runtime.InteropServices;

namespace Yeti.Backend;

/// <summary>Executing a compiled graph on a v2 device, and reading its pass timings back.</summary>
internal sealed partial class RenderGraph
{
    private GraphBarrier[] _scratch = new GraphBarrier[16];
    private StorageBinding[] _writes = new StorageBinding[8];
    private bool[] _topRowFirst = [];
    private int _currentPass = -1;

    // Timings: each executed frame's timed pass names by query, kept for the frames the GPU may lag (no allocation once warm).
    private const int TimingFrames = 4;
    private readonly long[] _timedFrame = [-1, -1, -1, -1];
    private readonly string?[][] _timedNames = [new string?[8], new string?[8], new string?[8], new string?[8]];
    private readonly int[] _timedCount = new int[TimingFrames];

    /// <summary>
    /// Runs the compiled graph on <paramref name="device"/>, inside its open v1 frame: for each live pass, its barriers
    /// (full tier), a timestamp and label (with <see cref="PassMarkers"/>), the pass begun with its declarations, the body, the pass ended; then the final
    /// barriers. Transients get their pooled resources first (created on first use; pool entries unused for a few frames
    /// are destroyed).
    /// </summary>
    /// <exception cref="InvalidOperationException">The graph isn't compiled, the compile found errors, or no frame is open.</exception>
    public void Execute(IGpuDevice2 device)
    {
        if (!_compiled) throw new InvalidOperationException("RenderGraph.Execute before Compile (or after a change).");
        if (HasErrors) throw new InvalidOperationException("RenderGraph.Execute with errors: " + FirstError());
        if (device.V1.FrameCommands == null) throw new InvalidOperationException("RenderGraph.Execute outside a frame (BeginFrame first).");
        if (device.Caps2.Tier != _caps.Tier) throw new InvalidOperationException("RenderGraph.Execute on a device of another tier than the graph was compiled for.");
        _executions++;
        ReleaseIdle(device.V1);
        CreatePooled(device.V1);
        InitRowOrder(device);
        var full = _caps.Tier == GpuTier.Full;
        var timings = TimingSlot(device.V1.Frame);
        try
        {
            var passes = CollectionsMarshal.AsSpan(_passes);
            for (var pi = 0; pi < passes.Length; pi++)
            {
                ref var p = ref passes[pi];
                if (!p.Live) continue;
                if (full) RecordBarriers(device, BarriersBefore(pi));
                _currentPass = pi;
                if (p.TimestampBegin >= 0)
                {
                    device.Timestamp(p.TimestampBegin);
                    Remember(timings, p.TimestampBegin - TimestampBase, p.Name);
                }
                if (_passMarkers) device.PushLabel(p.Name);
                Run(device, ref p);
                if (_passMarkers) device.PopLabel();
                if (p.TimestampBegin >= 0) device.Timestamp(p.TimestampBegin + 1);
                AfterPass(device, p);
            }
            if (full) RecordBarriers(device, FinalBarriers);
        }
        finally
        {
            _currentPass = -1;
        }
    }

    private string FirstError()
    {
        foreach (var e in _errors)
            if (!e.IsWarning) return e.ToString();
        return "";
    }

    private void Run(IGpuDevice2 device, ref PassEntry p)
    {
        _context.Begin(p.Name, p.Kind, device);
        switch (p.Kind)
        {
            case GraphPassKind.Render:
            case GraphPassKind.Clear:
            {
                var pass = RenderPassOf(p);
                CheckRowOrder(device, p);
                _context.SetSize(pass.Width, pass.Height);
                var encoder = device.BeginRender(pass);
                _context.SetEncoder(_checked.Wrap(encoder));
                p.Body?.Invoke(_context, p.State);
                device.EndRender();
                break;
            }
            case GraphPassKind.Compute:
            {
                var count = 0;
                for (var u = p.UseStart; u < p.UseStart + p.UseCount; u++)
                {
                    var use = _uses[u];
                    if (use.Usage != GraphUsage.StorageWrite) continue;
                    if (count == _writes.Length) Array.Resize(ref _writes, count * 2);
                    _writes[count++] = _resources[use.Resource].IsBuffer
                        ? StorageBinding.Of(use.Slot, BufferOf(use.Resource))
                        : StorageBinding.Of(use.Slot, TextureOf(use.Resource), use.Mip);
                }
                var encoder = device.BeginCompute(new GraphComputePass(p.Name, _writes.AsSpan(0, count), p.Dependent));
                _context.SetEncoder(_checked.Wrap(encoder));
                p.Body?.Invoke(_context, p.State);
                device.EndCompute();
                break;
            }
            case GraphPassKind.Copy:
            {
                var encoder = device.BeginCopy(p.Name);
                _context.SetEncoder(_checked.Wrap(encoder));
                p.Body?.Invoke(_context, p.State);
                device.EndCopy();
                break;
            }
            case GraphPassKind.Island:
            {
                _context.SetIsland(device.BeginIsland(p.Name));
                p.Body?.Invoke(_context, p.State);
                device.EndIsland();
                break;
            }
        }
        _context.End();
    }

    /// <summary>The render pass's attachments as physical textures, with the folded load operations.</summary>
    private GraphRenderPass RenderPassOf(in PassEntry p)
    {
        GraphColorTarget c0 = default, c1 = default, c2 = default, c3 = default;
        GraphDepthTarget depth = default;
        int colors = 0, width = 1, height = 1, samples = 1;
        var sized = false;
        GpuTexture rates = default;
        for (var u = p.UseStart; u < p.UseStart + p.UseCount; u++)
        {
            var use = _uses[u];
            if (use.Usage == GraphUsage.ShadingRateAttachment) rates = TextureOf(use.Resource); // M23b B4
            if (use.Usage is not (GraphUsage.ColorAttachment or GraphUsage.DepthAttachment or GraphUsage.DepthRead)) continue;
            var desc = DescOf(use.Resource);
            if (!sized) (width, height, samples, sized) = (desc.Width, desc.Height, Math.Max(1, desc.SampleCount), true);
            var texture = TextureOf(use.Resource);
            if (use.Usage == GraphUsage.ColorAttachment)
            {
                var resolve = use.Resolve >= 0 ? TextureOf(use.Resolve) : default;
                var target = new GraphColorTarget(texture, use.Load, use.Store, use.ClearColor, resolve);
                switch (use.Slot)
                {
                    case 0: c0 = target; break;
                    case 1: c1 = target; break;
                    case 2: c2 = target; break;
                    default: c3 = target; break;
                }
                colors = Math.Max(colors, use.Slot + 1);
            }
            else depth = new GraphDepthTarget(texture, use.Usage == GraphUsage.DepthRead ? LoadOp.Load : use.Load, use.Store, use.ClearDepth, use.Usage == GraphUsage.DepthRead);
        }
        return new GraphRenderPass(p.Name, colors, c0, c1, c2, c3, depth, width, height, samples, p.V1Conventions, rates);
    }

    private TextureDesc DescOf(int resource) => _phys[_resources[resource].Physical].Desc;

    /// <summary>The physical texture behind a resource of the running graph.</summary>
    internal GpuTexture TextureOf(int resource)
    {
        var r = _resources[resource];
        if (r.Imported) return r.Texture;
        if (r.Physical < 0) return default;
        var ph = _phys[r.Physical];
        return _pool[ph.Index].Texture;
    }

    /// <summary>The physical buffer behind a resource of the running graph.</summary>
    internal GpuBuffer BufferOf(int resource)
    {
        var r = _resources[resource];
        if (r.Imported) return r.Buffer;
        if (r.Physical < 0) return default;
        return _pool[_phys[r.Physical].Index].Buffer;
    }

    private void RecordBarriers(IGpuDevice2 device, ReadOnlySpan<GraphBarrier> barriers)
    {
        if (barriers.IsEmpty) return;
        if (_scratch.Length < barriers.Length) _scratch = new GraphBarrier[Math.Max(barriers.Length, _scratch.Length * 2)];
        for (var i = 0; i < barriers.Length; i++)
        {
            var b = barriers[i];
            var ph = _phys[b.Resource];
            _scratch[i] = ph.IsBuffer
                ? b with { Buffer = ph.Pooled ? _pool[ph.Index].Buffer : _resources[ph.Index].Buffer }
                : b with { Texture = ph.Pooled ? _pool[ph.Index].Texture : _resources[ph.Index].Texture };
        }
        device.Barriers(_scratch.AsSpan(0, barriers.Length));
    }

    /// <summary>Creates the pooled resources this compile uses that don't exist yet.</summary>
    private void CreatePooled(IGpuDevice device)
    {
        foreach (var slot in _pool)
        {
            if (!slot.UsedThisCompile) continue;
            slot.LastUsed = _executions;
            if (slot.IsBuffer && slot.Buffer.IsNull) slot.Buffer = device.CreateBuffer(slot.BufferDesc with { Name = "render graph transient" });
            else if (!slot.IsBuffer && slot.Texture.IsNull) slot.Texture = device.CreateTexture(slot.TextureDesc with { Name = "render graph transient" });
        }
    }

    /// <summary>Destroys pooled resources no execution used for a while (a resized or dropped target), keeping the slots.</summary>
    private void ReleaseIdle(IGpuDevice device)
    {
        var keep = Math.Max(2, _caps.FramesInFlight + 1);
        foreach (var slot in _pool)
        {
            if (slot.UsedThisCompile || _executions - slot.LastUsed <= keep) continue;
            if (!slot.Texture.IsNull) device.Destroy(slot.Texture);
            if (!slot.Buffer.IsNull) device.Destroy(slot.Buffer);
            slot.Texture = default;
            slot.Buffer = default;
        }
    }

    /// <summary>Destroys every pooled resource (the graph's owner shuts down, or the device changes).</summary>
    public void ReleasePool(IGpuDevice device)
    {
        foreach (var slot in _pool)
        {
            if (!slot.Texture.IsNull) device.Destroy(slot.Texture);
            if (!slot.Buffer.IsNull) device.Destroy(slot.Buffer);
        }
        _pool.Clear();
        _compiled = false;
    }

    // ------------------------------------------------------------------ row order (D-077 A4: islands own whole targets)

    private void InitRowOrder(IGpuDevice2 device)
    {
        if (_topRowFirst.Length < _resources.Count) _topRowFirst = new bool[Math.Max(_resources.Count, _topRowFirst.Length * 2)];
        var v1 = device.V1.Conventions.TopRowFirst;
        for (var i = 0; i < _resources.Count; i++) _topRowFirst[i] = v1;
    }

    /// <summary>The row order of a pass's writes: v2 passes write in the device's v2 convention, islands in v1's; a copy keeps its source's.</summary>
    private void AfterPass(IGpuDevice2 device, in PassEntry p)
    {
        var order = p.Kind == GraphPassKind.Island || p.V1Conventions ? device.V1.Conventions.TopRowFirst : device.Conventions2.TopRowFirst;
        var copied = order;
        for (var u = p.UseStart; u < p.UseStart + p.UseCount; u++)
            if (_uses[u].Usage == GraphUsage.CopySource) copied = _topRowFirst[_uses[u].Resource];
        for (var u = p.UseStart; u < p.UseStart + p.UseCount; u++)
        {
            var use = _uses[u];
            if (!GraphLayouts.Writes(use.Usage)) continue;
            _topRowFirst[use.Resource] = use.Usage == GraphUsage.CopyDestination ? copied ^ _context.FlippedCopy : order;
        }
    }

    /// <summary>A v2 render pass that loads an attachment whose rows are in the other order (an island's target on the full tier) breaks <see cref="GraphRule.MixedRowOrder"/>.</summary>
    private void CheckRowOrder(IGpuDevice2 device, in PassEntry p)
    {
        var order = p.V1Conventions ? device.V1.Conventions.TopRowFirst : device.Conventions2.TopRowFirst;
        for (var u = p.UseStart; u < p.UseStart + p.UseCount; u++)
        {
            var use = _uses[u];
            if (use.Usage is GraphUsage.ColorAttachment or GraphUsage.DepthAttachment && use.Load == LoadOp.Load && _topRowFirst[use.Resource] != order)
                Error(GraphRule.MixedRowOrder, p.Name, p.V1Conventions
                    ? $"'{_resources[use.Resource].Name}' was written by a v2 pass in the full tier's row order; a v1-conventions pass must overwrite (clear) it, not load it."
                    : $"'{_resources[use.Resource].Name}' was written by a v1 island in v1's row order; a v2 pass must overwrite (clear) it, not load it.");
        }
    }

    /// <summary>Whether <paramref name="texture"/>'s contents have their top row first in memory, as of the running pass.</summary>
    internal bool TopRowFirst(GraphTexture texture) => _topRowFirst[texture.Id - 1];

    // ------------------------------------------------------------------ the binding check

    /// <summary>Records <see cref="GraphRule.UndeclaredResource"/> when the running pass binds a texture of this graph it didn't declare.</summary>
    internal void CheckDeclared(GpuTexture texture, string what)
    {
        if (texture.IsNull || _currentPass < 0) return;
        // Transients may share a texture (aliasing): any of them declared by the pass will do.
        var owner = -1;
        for (var i = 0; i < _resources.Count; i++)
        {
            if (_resources[i].IsBuffer || _resources[i].First < 0 || TextureOf(i) != texture) continue;
            if (DeclaresIn(_currentPass, i)) return;
            if (owner < 0) owner = i;
        }
        if (owner < 0) return;
        Error(GraphRule.UndeclaredResource, _passes[_currentPass].Name, $"{what} binds '{_resources[owner].Name}', which the pass didn't declare.");
    }

    /// <summary>Records <see cref="GraphRule.UndeclaredResource"/> when the running pass binds a buffer of this graph it didn't declare.</summary>
    internal void CheckDeclared(GpuBuffer buffer, string what)
    {
        if (buffer.IsNull || _currentPass < 0) return;
        var owner = -1;
        for (var i = 0; i < _resources.Count; i++)
        {
            if (!_resources[i].IsBuffer || _resources[i].First < 0 || BufferOf(i) != buffer) continue;
            if (DeclaresIn(_currentPass, i)) return;
            if (owner < 0) owner = i;
        }
        if (owner < 0) return;
        Error(GraphRule.UndeclaredResource, _passes[_currentPass].Name, $"{what} binds '{_resources[owner].Name}', which the pass didn't declare.");
    }

    /// <summary>
    /// <see cref="CheckDeclared(GpuBuffer, string)"/> for an acceleration structure: through its storage buffer, the
    /// identity the graph knows it by (M23b B1).
    /// </summary>
    internal void CheckDeclaredStructure(GpuAccelerationStructure structure, string what)
    {
        if (structure.IsNull || _currentPass < 0 || _context.Device is not { } device) return;
        CheckDeclared(device.StorageOf(structure), what);
    }

    private bool DeclaresIn(int pass, int resource)
    {
        var p = _passes[pass];
        for (var u = p.UseStart; u < p.UseStart + p.UseCount; u++)
            if (_uses[u].Resource == resource) return true;
        return false;
    }

    // ------------------------------------------------------------------ timings

    private int TimingSlot(long frame)
    {
        var slot = (int)(frame % TimingFrames);
        _timedFrame[slot] = frame;
        _timedCount[slot] = 0;
        return slot;
    }

    private void Remember(int slot, int query, string name)
    {
        var index = query / 2;
        if (index >= _timedNames[slot].Length) Array.Resize(ref _timedNames[slot], Math.Max(index + 1, _timedNames[slot].Length * 2));
        _timedNames[slot][index] = name;
        _timedCount[slot] = Math.Max(_timedCount[slot], index + 1);
    }

    /// <summary>
    /// The GPU time of each timed pass in the completed frame <paramref name="completed"/> holds (the device's
    /// <see cref="IGpuDevice2.CompletedTimestamps"/>), added to <paramref name="into"/> as (pass name, milliseconds) in pass
    /// order. False when those timestamps aren't this graph's (another frame, no timestamps).
    /// </summary>
    public bool ReadTimings(ReadOnlySpan<GpuTimestamp> completed, List<(string Pass, double Milliseconds)> into)
    {
        if (completed.IsEmpty) return false;
        var frame = completed[0].Frame;
        var slot = (int)(frame % TimingFrames);
        if (_timedFrame[slot] != frame) return false;
        var found = false;
        for (var k = 0; k < _timedCount[slot]; k++)
        {
            ulong begin = 0, end = 0;
            bool hasBegin = false, hasEnd = false;
            foreach (var t in completed)
            {
                if (t.Query == TimestampBase + 2 * k) (begin, hasBegin) = (t.Nanoseconds, true);
                else if (t.Query == TimestampBase + 2 * k + 1) (end, hasEnd) = (t.Nanoseconds, true);
            }
            if (!hasBegin || !hasEnd || _timedNames[slot][k] is not { } name) continue;
            into.Add((name, end >= begin ? (end - begin) / 1_000_000.0 : 0));
            found = true;
        }
        return found;
    }
}

/// <summary>
/// What a pass body gets (one per graph, reused): the pass's encoder (or, in an island, the v1 command list), the
/// physical textures and buffers behind graph resources, the pass's size, and the row order of a texture's contents.
/// </summary>
internal sealed class GraphContext
{
    private readonly RenderGraph _graph;
    private ICommandEncoder? _encoder;
    private ICommandList? _island;

    internal GraphContext(RenderGraph graph) => _graph = graph;

    /// <summary>The running pass's name.</summary>
    public string PassName { get; private set; } = "";

    /// <summary>The running pass's kind.</summary>
    public GraphPassKind Kind { get; private set; }

    /// <summary>The device's tier.</summary>
    public GpuTier Tier { get; private set; }

    /// <summary>The device's v2 conventions.</summary>
    public GpuConventions2 Conventions { get; private set; }

    /// <summary>The device the graph runs on (null between passes).</summary>
    internal IGpuDevice2? Device { get; private set; }

    /// <summary>The render pass's target size (1×1 outside render passes).</summary>
    public int Width { get; private set; } = 1;

    /// <summary>The render pass's target height.</summary>
    public int Height { get; private set; } = 1;

    /// <summary>The pass's encoder (render, compute and copy passes).</summary>
    /// <exception cref="InvalidOperationException">Inside a v1 island (use <see cref="Island"/>).</exception>
    public ICommandEncoder Encoder => _encoder ?? throw new InvalidOperationException($"'{PassName}' is a v1 island: it records through Island.");

    /// <summary>The v1 command list (v1 islands only).</summary>
    /// <exception cref="InvalidOperationException">Outside an island.</exception>
    public ICommandList Island => _island ?? throw new InvalidOperationException($"'{PassName}' is a v2 pass: it records through Encoder.");

    /// <summary>Set by a copy pass body that blits with a vertical flip, so the destination's row order is tracked.</summary>
    internal bool FlippedCopy { get; private set; }

    /// <summary>The physical texture behind <paramref name="texture"/> for this frame.</summary>
    public GpuTexture Texture(GraphTexture texture) => _graph.TextureOf(texture.Id - 1);

    /// <summary>The physical buffer behind <paramref name="buffer"/> for this frame.</summary>
    public GpuBuffer Buffer(GraphBuffer buffer) => _graph.BufferOf(buffer.Id - 1);

    /// <summary>
    /// Whether <paramref name="texture"/>'s contents have their top row first in memory (written by a v2 pass on the full
    /// tier) or GL's bottom row first (v1 islands, and every pass on the portable tier). A reader that samples it flips its
    /// coordinates when this differs from its own target's (D-077 A4: islands own whole targets).
    /// </summary>
    public bool TopRowFirst(GraphTexture texture) => _graph.TopRowFirst(texture);

    /// <summary>Records that the copy pass's blit flipped rows (its destination's row order is the source's, inverted).</summary>
    public void MarkFlipped() => FlippedCopy = true;

    internal void Begin(string name, GraphPassKind kind, IGpuDevice2 device)
    {
        PassName = name;
        Kind = kind;
        Tier = device.Caps2.Tier;
        Conventions = device.Conventions2;
        Device = device;
        Width = Height = 1;
        FlippedCopy = false;
    }

    internal void SetSize(int width, int height) => (Width, Height) = (width, height);

    internal void SetEncoder(ICommandEncoder encoder) => _encoder = encoder;

    internal void SetIsland(ICommandList island) => _island = island;

    internal void End()
    {
        _encoder = null;
        _island = null;
        Device = null;
    }
}

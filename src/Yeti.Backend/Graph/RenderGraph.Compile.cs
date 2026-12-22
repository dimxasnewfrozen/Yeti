using System.Runtime.InteropServices;

namespace Yeti.Backend;

/// <summary>Compiling: checks, clear folding, culling, transient allocation, barriers, compute splitting, timestamps.</summary>
internal sealed partial class RenderGraph
{
    /// <summary>A physical resource of this compile: an import, or a pool slot.</summary>
    private struct PhysicalEntry
    {
        public bool IsBuffer;
        public bool Pooled;
        public int Index; // the resource (imports) or the pool slot
        public GraphLayout Resting;
        public ImportFlags Flags;
        public TextureDesc Desc;

        // Barrier derivation state.
        public bool Dirty; // accessed since it last rested
        public bool Written; // written since it last rested: its writes must become visible to everything after
        public int Current; // the resource whose contents it holds (transients alias), -1 before the first use
        public GraphLayout Layout;
        public GraphStage WriteStage; // a write not yet visible to everything
        public GraphAccess WriteAccess;
        public GraphStage Readers; // stages that read since the last write (or barrier)
        public GraphStage CoveredStage; // stages the last write is already visible to
        public GraphAccess CoveredAccess;
    }

    /// <summary>One pass's merged access to one physical resource.</summary>
    private struct AccessEntry
    {
        public int Pass;
        public int Physical;
        public int Resource;
        public GraphStage Stage;
        public GraphAccess Access;
        public GraphLayout Layout;
        public bool Write;
        public int Next; // the next access of the same physical, or -1
    }

    private const GraphAccess WriteAccesses = GraphAccess.AnyWrite;

    private readonly List<GraphBarrier> _barriers = [];
    private readonly List<PhysicalEntry> _phys = [];
    private readonly List<AccessEntry> _access = [];
    private bool[] _needed = [];
    private int[] _lastAccess = [];
    private int _finalStart;

    /// <summary>
    /// Compiles the declared graph for a device with <paramref name="caps"/> (allocation-free once the graph's shape has
    /// been seen). Returns false when it found an error (<see cref="Errors"/>; warnings don't count), and then
    /// <see cref="Execute"/> refuses to run it.
    /// </summary>
    public bool Compile(in GpuCaps2 caps)
    {
        _caps = caps;
        _errors.RemoveRange(_declarationErrors, _errors.Count - _declarationErrors);
        _barriers.Clear();
        _phys.Clear();
        _access.Clear();
        _finalStart = 0;
        FoldedClears = CulledPasses = AliasedTransients = TimestampOverflow = 0;
        var resources = CollectionsMarshal.AsSpan(_resources);
        var passes = CollectionsMarshal.AsSpan(_passes);
        foreach (ref var r in resources)
        {
            r.Physical = -1;
            r.First = r.Last = -1;
            r.Declared = false;
            r.TextureUsage = r.TextureDesc.Usage;
            r.BufferUsage = r.Imported ? r.BufferDesc.Usage : BufferUsage.None;
        }
        foreach (ref var p in passes)
        {
            p.Skipped = p.Folded = p.Live = p.Dependent = false;
            p.Ordinal = -1;
            p.BarrierStart = p.BarrierCount = 0;
            p.TimestampBegin = -1;
        }

        CheckDeclarations();
        FoldClears();
        Cull();
        Lifetimes();
        AssignPhysicals();
        Portable();
        if (caps.Tier == GpuTier.Full) DeriveBarriers();
        else _finalStart = 0;
        AssignTimestamps();
        _compiled = true;
        return !HasErrors;
    }

    // ------------------------------------------------------------------ 1. declarations

    private void CheckDeclarations()
    {
        var passes = CollectionsMarshal.AsSpan(_passes);
        for (var pi = 0; pi < passes.Length; pi++)
        {
            ref var p = ref passes[pi];
            if (p.Kind == GraphPassKind.Compute && !_caps.Has(GpuFeatures2.Compute))
            {
                p.Skipped = true;
                Error(GraphRule.UnsupportedOnTier, p.Name, GraphError.SkippedPrefix + " the device has no compute (GL 3.3), so the compute pass doesn't run.");
                continue;
            }
            int depthUses = 0, rateUses = 0, width = -1, height = -1, samples = -1;
            for (var u = p.UseStart; u < p.UseStart + p.UseCount; u++)
            {
                var use = _uses[u];
                var r = _resources[use.Resource];
                if (r.IsBuffer != IsBufferUsage(use.Usage) && use.Usage is not (GraphUsage.StorageRead or GraphUsage.StorageWrite or GraphUsage.IslandRead or GraphUsage.IslandWrite))
                    Error(GraphRule.InvalidDeclaration, p.Name, $"{use.Usage} of {(r.IsBuffer ? "buffer" : "texture")} '{NameOf(use.Resource)}'.");
                if (!KindAllows(p.Kind, use.Usage) && !(p.Kind == GraphPassKind.Render && use.Usage == GraphUsage.StorageWrite && r.IsBuffer))
                    Error(GraphRule.InvalidDeclaration, p.Name, $"{use.Usage} of '{NameOf(use.Resource)}' in a {p.Kind} pass.");
                if (IsAccelerationStructureUsage(use.Usage) && !_caps.Has(GpuFeatures2.RayQuery))
                    Error(GraphRule.UnsupportedOnTier, p.Name, $"{use.Usage} of '{NameOf(use.Resource)}': the {_caps.Tier} tier has no acceleration structures (GpuFeatures2.RayQuery).");
                if (use.Usage == GraphUsage.AccelerationStructureWrite && !r.Imported)
                    Error(GraphRule.InvalidDeclaration, p.Name, $"'{NameOf(use.Resource)}' is a transient; an acceleration structure is the device's (import its storage, IGpuDevice2.StorageOf).");
                if (GraphLayouts.Writes(use.Usage) && r.Imported && (r.Flags & ImportFlags.ReadOnly) != 0)
                    Error(GraphRule.WriteToReadOnly, p.Name, $"'{NameOf(use.Resource)}' is imported read-only.");
                if (use.Usage == GraphUsage.ShadingRateAttachment)
                {
                    // M23b B4: one R8Uint image per pass, on a device with VRS.
                    if (!_caps.Has(GpuFeatures2.VariableRateShading))
                        Error(GraphRule.UnsupportedOnTier, p.Name, $"the shading-rate attachment '{NameOf(use.Resource)}': the device has no variable-rate shading (GpuFeatures2.VariableRateShading).");
                    if (++rateUses > 1) Error(GraphRule.InvalidDeclaration, p.Name, "more than one shading-rate attachment.");
                    if (r.TextureDesc.Format != TextureFormat.R8Uint)
                        Error(GraphRule.InvalidDeclaration, p.Name, $"the shading-rate attachment '{NameOf(use.Resource)}' is {r.TextureDesc.Format}, not R8Uint.");
                }
                if (use.Usage is GraphUsage.DepthAttachment or GraphUsage.DepthRead && ++depthUses > 1)
                    Error(GraphRule.InvalidDeclaration, p.Name, "more than one depth attachment.");
                if (use.Usage is GraphUsage.ColorAttachment or GraphUsage.DepthAttachment or GraphUsage.DepthRead)
                {
                    var d = r.TextureDesc;
                    if (use.Usage == GraphUsage.ColorAttachment && use.Slot > 3) Error(GraphRule.InvalidDeclaration, p.Name, "more than four colour attachments.");
                    if (width < 0) (width, height, samples) = (d.Width, d.Height, Math.Max(1, d.SampleCount));
                    else if (d.Width != width || d.Height != height || Math.Max(1, d.SampleCount) != samples)
                        Error(GraphRule.AttachmentMismatch, p.Name, $"'{NameOf(use.Resource)}' is {d.Width}×{d.Height}×{Math.Max(1, d.SampleCount)}, another attachment {width}×{height}×{samples}.");
                }
                if (use.Usage == GraphUsage.Resolve)
                {
                    var d = r.TextureDesc;
                    if (Math.Max(1, d.SampleCount) != 1) Error(GraphRule.AttachmentMismatch, p.Name, $"the resolve target '{NameOf(use.Resource)}' is multisampled.");
                }
                // Feedback loops: one texture both read and written in the pass.
                for (var v = u + 1; v < p.UseStart + p.UseCount; v++)
                {
                    var other = _uses[v];
                    if (other.Resource != use.Resource) continue;
                    if (Conflicts(use.Usage, other.Usage, out var depthSampled))
                        Error(GraphRule.ReadWriteConflict, p.Name, $"'{NameOf(use.Resource)}' is both {use.Usage} and {other.Usage}.");
                    else if (depthSampled && !_caps.Has(GpuFeatures2.DepthReadOnlySampling))
                        Error(GraphRule.UnsupportedOnTier, p.Name, $"'{NameOf(use.Resource)}' is sampled while it is the read-only depth attachment; the {_caps.Tier} tier can't (SDL_gpu forbids it).");
                }
            }
        }
    }

    /// <summary>A resource's name for findings: its own, or <c>#n</c> (made only when a finding needs it, so a clean compile allocates nothing).</summary>
    private string NameOf(int resource) => _resources[resource].Name ?? $"#{resource + 1}";

    private static bool IsBufferUsage(GraphUsage usage) => usage is GraphUsage.Vertex or GraphUsage.Index or GraphUsage.Indirect or GraphUsage.Uniform
        || IsAccelerationStructureUsage(usage);

    /// <summary>Whether <paramref name="usage"/> is one of M23b B1's acceleration-structure usages (buffers, compute passes; reads in render passes too).</summary>
    internal static bool IsAccelerationStructureUsage(GraphUsage usage) =>
        usage is GraphUsage.AccelerationStructureInput or GraphUsage.AccelerationStructureWrite or GraphUsage.AccelerationStructureRead;

    private static bool KindAllows(GraphPassKind kind, GraphUsage usage) => usage switch
    {
        GraphUsage.ColorAttachment or GraphUsage.DepthAttachment => kind is GraphPassKind.Render or GraphPassKind.Clear,
        GraphUsage.DepthRead or GraphUsage.Resolve or GraphUsage.Vertex or GraphUsage.Index or GraphUsage.ShadingRateAttachment => kind == GraphPassKind.Render,
        GraphUsage.Indirect => kind is GraphPassKind.Render or GraphPassKind.Compute, // draw or dispatch arguments (M23 A6: recorded DispatchIndirect)
        GraphUsage.StorageWrite => kind == GraphPassKind.Compute,
        // M23b B1: builds run outside render passes (compute passes); ray queries trace in either.
        GraphUsage.AccelerationStructureInput or GraphUsage.AccelerationStructureWrite => kind == GraphPassKind.Compute,
        GraphUsage.CopySource or GraphUsage.CopyDestination => kind == GraphPassKind.Copy,
        GraphUsage.IslandRead or GraphUsage.IslandWrite => kind == GraphPassKind.Island,
        _ => kind is GraphPassKind.Render or GraphPassKind.Compute, // Sampled, StorageRead, Uniform
    };

    /// <summary>Whether two usages of one texture in one pass form a feedback loop; <paramref name="depthSampled"/> for the allowed read-only depth + sampled pair.</summary>
    private static bool Conflicts(GraphUsage a, GraphUsage b, out bool depthSampled)
    {
        depthSampled = (a == GraphUsage.DepthRead && b == GraphUsage.Sampled) || (b == GraphUsage.DepthRead && a == GraphUsage.Sampled);
        if (depthSampled) return false;
        if (a == GraphUsage.ShadingRateAttachment || b == GraphUsage.ShadingRateAttachment) return true; // M23b B4: its own layout, nothing else in the pass
        if (a is GraphUsage.StorageWrite && b is GraphUsage.StorageRead or GraphUsage.StorageWrite) return false; // read-write storage
        if (b is GraphUsage.StorageWrite && a is GraphUsage.StorageRead) return false;
        var aw = GraphLayouts.Writes(a);
        var bw = GraphLayouts.Writes(b);
        if (a is GraphUsage.IslandRead or GraphUsage.IslandWrite) return false; // islands declare loosely
        return aw || bw;
    }

    // ------------------------------------------------------------------ 2. clear folding

    private void FoldClears()
    {
        var passes = CollectionsMarshal.AsSpan(_passes);
        var uses = CollectionsMarshal.AsSpan(_uses);
        for (var c = 0; c < passes.Length; c++)
        {
            ref var clear = ref passes[c];
            if (clear.Kind != GraphPassKind.Clear || clear.UseCount != 1) continue;
            var cu = uses[clear.UseStart];
            for (var q = c + 1; q < passes.Length; q++)
            {
                ref var next = ref passes[q];
                if (next.Skipped) continue;
                var found = -1;
                for (var u = next.UseStart; u < next.UseStart + next.UseCount; u++)
                    if (uses[u].Resource == cu.Resource)
                    {
                        found = u;
                        break;
                    }
                if (found < 0) continue;
                ref var use = ref uses[found];
                // The next pass to touch the target loads it as a writable attachment of the same kind: it can clear it instead.
                if (next.Kind == GraphPassKind.Render && use.Usage == cu.Usage && use.Load == LoadOp.Load)
                {
                    use.Load = LoadOp.Clear;
                    use.ClearColor = cu.ClearColor;
                    use.ClearDepth = cu.ClearDepth;
                    clear.Folded = true;
                    FoldedClears++;
                }
                break;
            }
        }
    }

    // ------------------------------------------------------------------ 3. culling

    private void Cull()
    {
        if (_needed.Length < _resources.Count) _needed = new bool[Math.Max(_resources.Count, _needed.Length * 2)];
        Array.Clear(_needed, 0, _resources.Count);
        var passes = CollectionsMarshal.AsSpan(_passes);
        var uses = CollectionsMarshal.AsSpan(_uses);
        for (var pi = passes.Length - 1; pi >= 0; pi--)
        {
            ref var p = ref passes[pi];
            if (p.Skipped || p.Folded) continue;
            var live = p.Kind == GraphPassKind.Island || p.NeverCull;
            for (var u = p.UseStart; u < p.UseStart + p.UseCount && !live; u++)
            {
                var use = uses[u];
                if (!GraphLayouts.Writes(use.Usage)) continue;
                if (_resources[use.Resource].Imported || _needed[use.Resource]) live = true;
            }
            if (!live)
            {
                CulledPasses++;
                continue;
            }
            p.Live = true;
            // Whole overwrites end the need for earlier contents; reads, loads and partial writes keep earlier writers.
            for (var u = p.UseStart; u < p.UseStart + p.UseCount; u++)
                if (FullWrite(uses[u])) _needed[uses[u].Resource] = false;
            for (var u = p.UseStart; u < p.UseStart + p.UseCount; u++)
                if (!FullWrite(uses[u])) _needed[uses[u].Resource] = true;
        }
    }

    /// <summary>Whether a use overwrites the whole resource without reading it: an attachment that clears or doesn't care, or a resolve target.</summary>
    private static bool FullWrite(in UseEntry use) => use.Usage switch
    {
        GraphUsage.ColorAttachment or GraphUsage.DepthAttachment => use.Load != LoadOp.Load,
        GraphUsage.Resolve => true,
        _ => false,
    };

    // ------------------------------------------------------------------ 4. lifetimes and usage

    private void Lifetimes()
    {
        var passes = CollectionsMarshal.AsSpan(_passes);
        var resources = CollectionsMarshal.AsSpan(_resources);
        var ordinal = 0;
        for (var pi = 0; pi < passes.Length; pi++)
        {
            ref var p = ref passes[pi];
            for (var u = p.UseStart; u < p.UseStart + p.UseCount; u++) resources[_uses[u].Resource].Declared = true;
            if (!p.Live) continue;
            p.Ordinal = ordinal;
            for (var u = p.UseStart; u < p.UseStart + p.UseCount; u++)
            {
                var use = _uses[u];
                ref var r = ref resources[use.Resource];
                if (r.First < 0)
                {
                    r.First = ordinal;
                    // A transient's first use must write it, whole: anything else reads undefined contents.
                    if (!r.Imported && !FullWrite(use) && use.Usage is not (GraphUsage.StorageWrite or GraphUsage.CopyDestination or GraphUsage.IslandWrite))
                        Error(GraphRule.ReadBeforeWrite, p.Name, $"the transient '{r.Name}' is used as {use.Usage}{(use.Usage is GraphUsage.ColorAttachment or GraphUsage.DepthAttachment ? " with LoadOp.Load" : "")} before anything wrote it.");
                }
                r.Last = ordinal;
                if (r.IsBuffer) r.BufferUsage |= BufferUsageOf(use.Usage);
                else r.TextureUsage |= TextureUsageOf(use.Usage);
            }
            ordinal++;
        }
        for (var i = 0; i < resources.Length; i++)
            if (!resources[i].Imported && !resources[i].Declared)
                Error(GraphRule.UnusedResource, null, $"the transient '{resources[i].Name ?? $"#{i + 1}"}' is declared but no pass uses it.");
    }

    private static TextureUsage TextureUsageOf(GraphUsage usage) => usage switch
    {
        GraphUsage.Sampled => TextureUsage.Sampled,
        GraphUsage.StorageRead or GraphUsage.StorageWrite => TextureUsage.Storage,
        GraphUsage.ColorAttachment or GraphUsage.DepthAttachment or GraphUsage.DepthRead or GraphUsage.Resolve => TextureUsage.RenderTarget,
        GraphUsage.ShadingRateAttachment => TextureUsage.ShadingRate,
        _ => TextureUsage.None, // copies: every texture can be copied
    };

    private static BufferUsage BufferUsageOf(GraphUsage usage) => usage switch
    {
        GraphUsage.Vertex => BufferUsage.Vertex,
        GraphUsage.Index => BufferUsage.Index,
        GraphUsage.Indirect => BufferUsage.Indirect,
        GraphUsage.Uniform => BufferUsage.Uniform,
        GraphUsage.StorageRead or GraphUsage.StorageWrite => BufferUsage.Storage,
        _ => BufferUsage.None,
    };

    // ------------------------------------------------------------------ 5. physical resources

    private void AssignPhysicals()
    {
        var resources = CollectionsMarshal.AsSpan(_resources);
        foreach (var slot in _pool)
        {
            slot.BusyUntil = -1;
            slot.UsedThisCompile = false;
        }
        // Imports first, one physical each.
        for (var i = 0; i < resources.Length; i++)
        {
            ref var r = ref resources[i];
            if (!r.Imported || r.First < 0) continue;
            r.Physical = _phys.Count;
            _phys.Add(new PhysicalEntry
            {
                IsBuffer = r.IsBuffer, Index = i, Flags = r.Flags, Desc = r.TextureDesc,
                Resting = r.IsBuffer ? GraphLayout.Undefined : GraphLayouts.Resting(r.TextureDesc),
            });
        }
        // Transients in order of first use: a slot of the same description whose last transient ended earlier, else a new one.
        var passes = CollectionsMarshal.AsSpan(_passes);
        foreach (ref var p in passes)
        {
            if (!p.Live) continue;
            for (var u = p.UseStart; u < p.UseStart + p.UseCount; u++)
            {
                ref var r = ref resources[_uses[u].Resource];
                if (r.Imported || r.Physical >= 0 || r.First != p.Ordinal) continue;
                var desc = r.IsBuffer ? default : r.TextureDesc with { Usage = r.TextureDesc.Usage | r.TextureUsage, Name = null };
                var bufferDesc = r.IsBuffer ? new BufferDesc(r.BufferDesc.Size, r.BufferUsage) : default;
                if (!r.IsBuffer && desc.Usage == TextureUsage.None) desc = desc with { Usage = TextureUsage.Sampled };
                // v1's write-once rule (D-073) forbids a copy into a texture something touched earlier in the frame, so on the
                // portable tier a transient a copy writes first gets a texture of its own this frame.
                var fresh = _caps.Tier == GpuTier.Portable && _uses[u].Usage == GraphUsage.CopyDestination;
                var slotIndex = -1;
                for (var s = 0; s < _pool.Count; s++)
                {
                    var slot = _pool[s];
                    if (slot.IsBuffer != r.IsBuffer || slot.BusyUntil >= r.First || (fresh && slot.UsedThisCompile)) continue;
                    if (r.IsBuffer ? slot.BufferDesc != bufferDesc : slot.TextureDesc != desc) continue;
                    slotIndex = s;
                    break;
                }
                if (slotIndex < 0)
                {
                    _pool.Add(new PoolSlot { IsBuffer = r.IsBuffer, TextureDesc = desc, BufferDesc = bufferDesc });
                    slotIndex = _pool.Count - 1;
                }
                var chosen = _pool[slotIndex];
                if (chosen.UsedThisCompile) AliasedTransients++;
                chosen.UsedThisCompile = true;
                chosen.BusyUntil = r.Last;
                // One physical entry per pool slot in this compile.
                var physical = -1;
                for (var i = 0; i < _phys.Count; i++)
                    if (_phys[i].Pooled && _phys[i].Index == slotIndex)
                    {
                        physical = i;
                        break;
                    }
                if (physical < 0)
                {
                    physical = _phys.Count;
                    _phys.Add(new PhysicalEntry
                    {
                        IsBuffer = r.IsBuffer, Pooled = true, Index = slotIndex, Flags = ImportFlags.Discard, Desc = desc,
                        Resting = r.IsBuffer ? GraphLayout.Undefined : GraphLayouts.Resting(desc),
                    });
                }
                r.Physical = physical;
            }
        }
    }

    // ------------------------------------------------------------------ 6. the portable tier: compute splitting, one consumer

    private void Portable()
    {
        var passes = CollectionsMarshal.AsSpan(_passes);
        foreach (ref var p in passes)
        {
            if (!p.Live || p.Kind != GraphPassKind.Compute || p.Independent) continue;
            for (var u = p.UseStart; u < p.UseStart + p.UseCount; u++)
                if (_uses[u].Usage == GraphUsage.StorageWrite)
                {
                    p.Dependent = true;
                    break;
                }
        }
        if (_caps.Tier != GpuTier.Portable) return;
        // SDL_gpu orders a buffer's write before one later kind of use in graphics (D-076 S1).
        for (var ri = 0; ri < _resources.Count; ri++)
        {
            if (!_resources[ri].IsBuffer || _resources[ri].First < 0) continue;
            var written = false;
            var kinds = 0;
            foreach (ref var p in passes)
            {
                if (!p.Live) continue;
                for (var u = p.UseStart; u < p.UseStart + p.UseCount; u++)
                {
                    var use = _uses[u];
                    if (use.Resource != ri) continue;
                    if (GraphLayouts.Writes(use.Usage))
                    {
                        written = true;
                        kinds = 0;
                        continue;
                    }
                    if (!written || p.Kind != GraphPassKind.Render || use.Usage is not (GraphUsage.Vertex or GraphUsage.Index or GraphUsage.Indirect or GraphUsage.StorageRead))
                        continue;
                    kinds |= 1 << (int)use.Usage;
                    if ((kinds & (kinds - 1)) != 0)
                    {
                        Error(GraphRule.SecondConsumer, p.Name, $"the buffer '{_resources[ri].Name}' was written in the frame and is now read as {use.Usage} after another kind of read; "
                            + "SDL_gpu orders the write before one kind only (keep indirect arguments in their own buffer).");
                        kinds = 0;
                    }
                }
            }
        }
    }

    // ------------------------------------------------------------------ 7. barriers (full tier)

    private void DeriveBarriers()
    {
        var passes = CollectionsMarshal.AsSpan(_passes);
        BuildAccesses(passes);
        var phys = CollectionsMarshal.AsSpan(_phys);
        foreach (ref var ph in phys) Enter(ref ph);

        var a = 0;
        foreach (ref var p in passes)
        {
            if (!p.Live) continue;
            p.BarrierStart = _barriers.Count;
            if (p.Kind == GraphPassKind.Island)
            {
                // Everything back to rest before v1 code runs. The island's own v1 work ends with the device's resting barriers, so
                // afterwards each resource is as if just imported (Export leaves it so), contents kept.
                for (var i = 0; i < phys.Length; i++) Export(i, ref phys[i], island: true);
                p.BarrierCount = _barriers.Count - p.BarrierStart;
                continue;
            }
            for (; a < _access.Count && _access[a].Pass == p.Ordinal; a++) Access(a, ref phys[_access[a].Physical]);
            p.BarrierCount = _barriers.Count - p.BarrierStart;
        }
        _finalStart = _barriers.Count;
        for (var i = 0; i < phys.Length; i++) Export(i, ref phys[i], island: false);
    }

    /// <summary>Merges each live pass's uses into one access per physical resource, linking each to the next access of the same resource.</summary>
    private void BuildAccesses(ReadOnlySpan<PassEntry> passes)
    {
        foreach (ref readonly var p in passes)
        {
            if (!p.Live || p.Kind == GraphPassKind.Island) continue;
            var start = _access.Count;
            for (var u = p.UseStart; u < p.UseStart + p.UseCount; u++)
            {
                var use = _uses[u];
                var r = _resources[use.Resource];
                var physical = r.Physical;
                var resting = _phys[physical].Resting;
                var kind = p.Kind == GraphPassKind.Clear ? GraphPassKind.Render : p.Kind;
                var (stage, access, layout) = GraphLayouts.Of(use.Usage, kind, resting, use.Load == LoadOp.Load);
                var write = GraphLayouts.Writes(use.Usage);
                var merged = -1;
                for (var i = start; i < _access.Count; i++)
                    if (_access[i].Physical == physical)
                    {
                        merged = i;
                        break;
                    }
                if (merged < 0)
                {
                    _access.Add(new AccessEntry
                    {
                        Pass = p.Ordinal, Physical = physical, Resource = use.Resource, Stage = stage, Access = access, Layout = layout, Write = write, Next = -1,
                    });
                    continue;
                }
                ref var m = ref CollectionsMarshal.AsSpan(_access)[merged];
                m.Stage |= stage;
                m.Access |= access;
                if (m.Layout != layout)
                    m.Layout = m.Layout == GraphLayout.General || layout == GraphLayout.General ? GraphLayout.General
                        : m.Layout == GraphLayout.DepthReadOnly || layout == GraphLayout.DepthReadOnly ? GraphLayout.DepthReadOnly
                        : write ? layout : m.Layout;
                m.Write |= write;
            }
        }
        if (_lastAccess.Length < _phys.Count) _lastAccess = new int[Math.Max(_phys.Count, _lastAccess.Length * 2)];
        Array.Fill(_lastAccess, -1, 0, _phys.Count);
        var accesses = CollectionsMarshal.AsSpan(_access);
        for (var i = 0; i < accesses.Length; i++)
        {
            var previous = _lastAccess[accesses[i].Physical];
            if (previous >= 0) accesses[previous].Next = i;
            _lastAccess[accesses[i].Physical] = i;
        }
    }

    /// <summary>
    /// The state a resource enters the graph in: its resting layout, with every earlier write already visible (the v1
    /// v1 contract's barriers end that way) but readers anywhere (a write must wait for them). Discarded contents start undefined.
    /// </summary>
    private static void Enter(ref PhysicalEntry ph)
    {
        ph.Dirty = false;
        ph.Written = false;
        ph.Current = -1;
        ph.Layout = (ph.Flags & ImportFlags.Discard) != 0 ? GraphLayout.Undefined : ph.Resting;
        ph.WriteStage = GraphStage.None;
        ph.WriteAccess = GraphAccess.None;
        ph.Readers = GraphStage.AllCommands;
        ph.CoveredStage = GraphStage.AllCommands;
        ph.CoveredAccess = GraphAccess.MemoryRead | GraphAccess.MemoryWrite;
    }

    private void Access(int index, ref PhysicalEntry ph)
    {
        var a = _access[index];
        // A transient taking over a pooled resource (or a discarded import's first use): its contents start undefined.
        var discard = ph.Current != a.Resource && (ph.Pooled || (ph.Flags & ImportFlags.Discard) != 0);
        ph.Dirty = true;
        ph.Current = a.Resource;
        var from = discard ? GraphLayout.Undefined : ph.Layout;
        var src = ph.WriteStage | ph.Readers;
        if (!ph.IsBuffer && (from != a.Layout || discard))
        {
            var (dstStage, dstAccess) = a.Write ? (a.Stage, a.Access) : Readers(index);
            Emit(a.Physical, false, from, a.Layout, src, ph.WriteAccess, dstStage, dstAccess);
            ph.Layout = a.Layout;
            if (a.Write) Wrote(ref ph, a);
            else
            {
                ph.WriteStage = GraphStage.None;
                ph.WriteAccess = GraphAccess.None;
                ph.Readers = dstStage;
                ph.CoveredStage = dstStage;
                ph.CoveredAccess = dstAccess;
            }
            return;
        }
        if (a.Write)
        {
            // Write after write (make it available first) or after reads (wait for them).
            if (src != GraphStage.None) Emit(a.Physical, ph.IsBuffer, ph.Layout, ph.Layout, src, ph.WriteAccess, a.Stage, a.Access);
            Wrote(ref ph, a);
            return;
        }
        // Read after write: one barrier makes the write visible to every reader up to the next write. Later hazards chain
        // through those readers (they run after the write), so the write itself needs no further barrier.
        if (ph.WriteStage != GraphStage.None && ((a.Stage & ~ph.CoveredStage) != 0 || (a.Access & ~ph.CoveredAccess) != 0))
        {
            var (dstStage, dstAccess) = Readers(index);
            Emit(a.Physical, ph.IsBuffer, ph.Layout, ph.Layout, ph.WriteStage, ph.WriteAccess, dstStage, dstAccess);
            ph.WriteStage = GraphStage.None;
            ph.WriteAccess = GraphAccess.None;
            ph.Readers |= dstStage;
            ph.CoveredStage |= dstStage;
            ph.CoveredAccess |= dstAccess;
        }
        ph.Readers |= a.Stage;
    }

    private static void Wrote(ref PhysicalEntry ph, in AccessEntry a)
    {
        ph.Written = true;
        ph.WriteStage = a.Stage;
        ph.WriteAccess = a.Access & WriteAccesses;
        ph.Readers = GraphStage.None;
        ph.CoveredStage = GraphStage.None;
        ph.CoveredAccess = GraphAccess.None;
    }

    /// <summary>The stages and accesses of access <paramref name="index"/> and every following read of its resource in the same layout, up to the next write.</summary>
    private (GraphStage Stage, GraphAccess Access) Readers(int index)
    {
        var first = _access[index];
        var stage = first.Stage;
        var access = first.Access;
        for (var i = first.Next; i >= 0; i = _access[i].Next)
        {
            var next = _access[i];
            if (next.Write || next.Layout != first.Layout || IslandBetween(first.Pass, next.Pass)) break;
            stage |= next.Stage;
            access |= next.Access;
        }
        return (stage, access);
    }

    private bool IslandBetween(int fromOrdinal, int toOrdinal)
    {
        foreach (var p in _passes)
            if (p.Live && p.Kind == GraphPassKind.Island && p.Ordinal > fromOrdinal && p.Ordinal < toOrdinal) return true;
        return false;
    }

    /// <summary>
    /// Returns a resource to rest (or to the presentation engine): its layout, and its writes visible to everything after
    /// it. A transient's writes matter after the graph only when an island follows (its contents are discarded at the
    /// next frame's first use), so at the end it only goes back to its resting layout.
    /// </summary>
    private void Export(int physical, ref PhysicalEntry ph, bool island)
    {
        if (!ph.Dirty) return;
        var publish = island || !ph.Pooled;
        var present = (ph.Flags & ImportFlags.Present) != 0;
        var to = present ? GraphLayout.Present : ph.Resting;
        if (ph.IsBuffer)
        {
            if (ph.Written && publish)
                Emit(physical, true, GraphLayout.Undefined, GraphLayout.Undefined, ph.WriteStage | ph.Readers, ph.WriteAccess, GraphStage.AllCommands, GraphAccess.MemoryRead | GraphAccess.MemoryWrite);
        }
        else if (ph.Layout != to || (ph.Written && publish))
        {
            if (present) Emit(physical, false, ph.Layout, to, ph.WriteStage | ph.Readers, ph.WriteAccess, GraphStage.None, GraphAccess.None);
            else Emit(physical, false, ph.Layout, to, ph.WriteStage | ph.Readers, ph.WriteAccess, GraphStage.AllCommands, GraphAccess.MemoryRead | GraphAccess.MemoryWrite);
        }
        ph.Layout = to;
        ph.WriteStage = GraphStage.None;
        ph.WriteAccess = GraphAccess.None;
        ph.Readers = GraphStage.AllCommands;
        ph.CoveredStage = GraphStage.AllCommands;
        ph.CoveredAccess = GraphAccess.MemoryRead | GraphAccess.MemoryWrite;
        ph.Dirty = false; // Current stays: a transient's contents survive an island
        ph.Written = false;
    }

    private void Emit(int physical, bool buffer, GraphLayout from, GraphLayout to, GraphStage srcStage, GraphAccess srcAccess, GraphStage dstStage, GraphAccess dstAccess) =>
        _barriers.Add(new GraphBarrier(physical, buffer, from, to, srcStage, srcAccess, dstStage, dstAccess));

    // ------------------------------------------------------------------ 8. timestamps

    private void AssignTimestamps()
    {
        if (!_passMarkers || !_caps.Has(GpuFeatures2.Timestamps)) return;
        var capacity = _caps.TimestampsPerFrame / 2;
        var passes = CollectionsMarshal.AsSpan(_passes);
        foreach (ref var p in passes)
        {
            if (!p.Live) continue;
            if (p.Ordinal < capacity) p.TimestampBegin = TimestampBase + 2 * p.Ordinal;
            else TimestampOverflow++;
        }
    }
}

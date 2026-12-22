using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Yeti.Backend;

namespace Yeti.Graphics;

/// <summary>
/// The compute + <c>drawIndexedIndirectCount</c> fallback for full-tier GPUs that draw counts from
/// buffers but have no mesh shaders (or with <see cref="MeshletRendering.FallbackVariable"/>). A camera's meshlet draws
/// are queued (their draw record written as the classic v2 path writes it); at <see cref="FinishOcclusion"/> the camera's
/// section ends, one compute pass culls every queued draw's meshlets (meshlet_cull.comp: meshlet.task's decision, so the
/// same frustum, cone and two-pass Hi-Z tests) into compacted indexed indirect commands and a count per draw, and a new
/// section draws each with one <c>drawIndexedIndirectCount</c> through the classic vertex path and the meshlet buffer's
/// index section. With occlusion the early commands draw first; then the Hi-Z pyramid, a late cull pass and the late
/// commands. The pixels are the classic path's (same vertex stage, same triangles). Shadow atlases keep the classic path.
/// </summary>
internal sealed partial class MeshDraw
{
    private GpuShader _cullShader;
    private GpuComputePipeline _cullPipeline;
    private readonly List<CulledDraw> _culled = [];
    private uint[] _culledPush = new uint[16 * (MeshletPushBytes / 4)];
    private readonly byte[] _cullPush = new byte[MeshletPushBytes];
    private readonly HeapUse[] _cullUses = new HeapUse[2 + MeshletOcclusion.MaxLevels];
    private readonly StorageBinding[] _cullWrites = new StorageBinding[3];
    private GpuBuffer _args;
    private ulong _argsAddress;
    private int _argsWords, _argsUsed;
    private long _argsFrame = -1;
    private static readonly byte[] Zeros = new byte[4096];

    /// <summary>The words of one indexed indirect command (<c>VkDrawIndexedIndirectCommand</c>).</summary>
    internal const int CommandWords = 5;

    /// <summary>A meshlet draw queued until the camera's section ends, when one compute pass culls them all.</summary>
    private readonly record struct CulledDraw(GpuPipeline Pipeline, V2Twin Twin, GpuProgram Program, MeshGpu Mesh, MeshletGpu Meshlets, BufferSlice Record,
        BufferSlice Instances, int Rows, bool Occlude, bool Instanced);

    /// <summary>
    /// The compute fallback's cull kernel (<see cref="LitInterface2.CompileMeshletCull(string, Microsoft.Extensions.Logging.ILogger?)"/>),
    /// set by the lit shader where the fallback draws meshlets; none: no fallback.
    /// </summary>
    public GpuShader MeshletCullKernel
    {
        get => _cullShader;
        set
        {
            _cullShader = value;
            _cullPipeline = default;
        }
    }

    /// <summary>Meshlet draws made through the compute fallback (tests).</summary>
    public int CulledDraws { get; private set; }

    /// <summary>Queued fallback draws waiting for <see cref="FinishOcclusion"/> (tests).</summary>
    internal int PendingCulledDraws => _culled.Count;

    /// <summary>
    /// Whether this draw takes the compute fallback: the kernel exists, a camera (not an atlas) draws a lit twin, the mesh
    /// has a meshlet buffer with an index section, and the draw is order-independent (see <see cref="UsesMeshlets"/>).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool UsesCulled(V2Twin twin, MeshGpu mesh, in PipelineDesc pipeline, Color albedo, out MeshletGpu meshlets)
    {
        meshlets = mesh.Meshlets!;
        return !_cullShader.IsNull && !_depthOnly && twin.Kind == V2ProgramKind.Lit && ReferenceEquals(twin.DrawInterface, LitInterface2.Mesh) && meshlets is { IndexOffset: >= 0, OpaqueColors: true } && albedo.A == 255
            && pipeline.Primitive == Primitive.Triangles && Meshlets is { Enabled: true } && _v2!.Device2.Caps2.Has(GpuFeatures2.DrawIndirectCount)
            && WindResponse == Vector4.Zero; // the meshlet cones and bounds don't know the wind
    }

    /// <summary>
    /// Queues one fallback draw: its record, its push words for the cull kernel (as a meshlet draw's: the meshlet buffer,
    /// the culling, the instances in <paramref name="instances"/> when <paramref name="instanceCount"/> is above 0, the
    /// occlusion), and the classic v2 pipeline that draws its commands.
    /// </summary>
    private void QueueCulledV2(V2Twin twin, GpuProgram program, MeshGpu mesh, MeshletGpu meshlets, in PipelineDesc v1, in Matrix4x4 transform, Color albedo,
        ReadOnlySpan<TextureBinding> textures, BufferSlice instances, int instanceCount)
    {
        if (!Active) throw new InvalidOperationException("MeshDraw needs a camera on the device (MeshDraw.Active).");
        var cmd = _cmd!;
        var device = _v2!.Device2;
        if (_v2CameraDirty) PrepareCameraV2();
        var instanced = instanceCount > 0;
        var data = _record.AsSpan();
        FillRecord(twin, program, device, data, transform, albedo, textures, skinned: false, instanced);
        var draw = _drawArena.Write(cmd, device, _device!.Frame, data);
        var settings = Meshlets!;
        var flags = MeshletFlags(settings, v1, instanced);
        var rows = Math.Max(1, instanceCount);
        var view = _occlusionView;
        var occlude = view != null && Occludes(v1) && MeshletOcclusion.Allocate(view, (long)meshlets.Count * rows, out _);
        if (occlude) flags |= MeshletEarly | (view!.History ? 0 : MeshletNoHistory);
        if (view != null && settings.GpuStatistics && !_occlusion!.CountersBuffer.IsNull) flags |= MeshletStats;
        var words = MeshletPushBytes / 4;
        if ((_culled.Count + 1) * words > _culledPush.Length) Array.Resize(ref _culledPush, _culledPush.Length * 2);
        var push = _culledPush.AsSpan(_culled.Count * words, words);
        push.Clear();
        draw.Push(push);
        push[2] = device.HeapIndexOf(meshlets.Buffer).Value;
        push[3] = (uint)meshlets.Count;
        push[4] = flags;
        push[5] = instanced ? device.HeapIndexOf(instances.Buffer).Value : 0;
        push[6] = instanced ? (uint)(instances.Offset / 4) : 0;
        if (view != null && (occlude || (flags & MeshletStats) != 0))
            _occlusion!.Push(push, view, occlude ? view.Used - meshlets.Count * rows : 0, late: false, device);
        _culled.Add(new CulledDraw(Pipeline2(twin, v1), twin, program, mesh, meshlets, draw.Slice, instances, rows, occlude, instanced));
        V2Draws++;
        MeshletDraws++;
        CulledDraws++;
        if (Stats is { } stats)
        {
            stats.MeshletDraws++;
            stats.MeshletsSubmitted += (long)meshlets.Count * rows;
            if (settings.CpuStatistics && meshlets.Cpu != null && !instanced) CountCulled(stats, meshlets.Cpu, transform, flags);
        }
    }

    /// <summary>The culling flags of a meshlet draw: the frustum, the cones (a perspective view that culls back faces), instancing.</summary>
    private uint MeshletFlags(MeshletRendering settings, in PipelineDesc v1, bool instanced)
    {
        var flags = settings.FrustumCulling ? MeshletFrustum : 0u;
        // The cones assume a perspective eye and culled back faces (the view's culling: v1's flipped passes cull the front).
        if (settings.ConeCulling && _view.Projection.M44 == 0 && v1.Cull == _view.Cull && v1.Cull != CullMode.None) flags |= MeshletCone;
        return instanced ? flags | MeshletInstanced : flags;
    }

    /// <summary>Whether a draw's depth state lets it take part in occlusion culling: tested and written, as the opaque geometry does.</summary>
    private static bool Occludes(in PipelineDesc v1) => v1.Depth.Test && v1.Depth.Write && (v1.Depth.Compare is CompareOp.LessEqual or CompareOp.Less);

    /// <summary>
    /// One cull pass over the queued draws (outside a render pass): the early (or only) pass, or with <paramref name="late"/>
    /// the late pass of the occluded ones. Returns the arguments' first word of this pass (the counts, one per draw, then
    /// the commands), for <see cref="DrawCulled"/>.
    /// </summary>
    private int CullPass(bool late)
    {
        var cmd = _cmd!;
        var list = _v2!;
        var device = list.Device2;
        var count = 0;
        long commands = 0;
        foreach (var d in _culled)
        {
            if (late && !d.Occlude) continue;
            count++;
            commands += (long)d.Meshlets.Count * d.Rows;
        }
        var first = ReserveArgs(count + (int)commands * CommandWords, count);
        var cullPipeline = _cullPipeline.IsNull ? _cullPipeline = device.GetComputePipeline2(new ComputePipelineDesc(_cullShader)) : _cullPipeline;
        var view = _occlusionView;
        var writes = 0;
        _cullWrites[writes++] = StorageBinding.Of(0, _args);
        if (view != null && late) _cullWrites[writes++] = StorageBinding.Of(1, view.Visibility);
        if (_occlusion?.CountersBuffer.IsNull == false) _cullWrites[writes++] = StorageBinding.Of(2, _occlusion.CountersBuffer);
        cmd.BeginComputePass(_cullWrites.AsSpan(0, writes), late ? "meshlet cull (late)" : "meshlet cull");
        if (view != null)
        {
            var uses = _occlusion!.Uses(view, late, _cullUses);
            list.UseHeap(_cullUses.AsSpan(late ? 1 : 0, late ? uses - 1 : 1)); // the levels (late) or the visibility read (early); the writes are the pass's
        }
        cmd.BindComputePipeline(cullPipeline);
        var words = MeshletPushBytes / 4;
        var push = MemoryMarshal.Cast<byte, uint>(_cullPush.AsSpan());
        var slot = 0;
        var command = first + count;
        for (var i = 0; i < _culled.Count; i++)
        {
            var d = _culled[i];
            if (late && !d.Occlude) continue;
            _culledPush.AsSpan(i * words, words).CopyTo(push);
            if (late)
            {
                push[4] = (push[4] & ~MeshletEarly) | MeshletLate;
                _occlusion!.Push(push, view!, (int)push[MeshletOcclusion.BaseWord], late: true, device);
            }
            push[MeshletOcclusion.ArgsWord] = (uint)_argsAddress;
            push[MeshletOcclusion.ArgsWord + 1] = (uint)(_argsAddress >> 32);
            push[MeshletOcclusion.CountWord] = (uint)(first + slot);
            push[MeshletOcclusion.CommandWord] = (uint)command;
            list.PushConstants(_cullPush);
            cmd.Dispatch((d.Meshlets.Count + 63) / 64, d.Rows);
            slot++;
            command += d.Meshlets.Count * d.Rows * CommandWords;
        }
        cmd.EndComputePass();
        return first;
    }

    /// <summary>Draws the queued draws' commands of one cull pass (<paramref name="first"/>: its arguments' first word) in the open section.</summary>
    private void DrawCulled(int first, bool late)
    {
        var cmd = _cmd!;
        var list = _v2!;
        var count = 0;
        foreach (var d in _culled)
            if (!late || d.Occlude) count++;
        var command = first + count;
        var slot = 0;
        foreach (var d in _culled)
        {
            if (late && !d.Occlude) continue;
            cmd.BindPipeline(d.Pipeline);
            if (d.Twin.Kind == V2ProgramKind.Lit) ViewConstants(d.Twin, d.Program, list);
            var next = d.Mesh.Bind(_slices, false);
            cmd.BindVertexBuffers(0, _slices.AsSpan(0, next));
            if (d.Instanced)
            {
                _slices[0] = d.Instances;
                cmd.BindVertexBuffers(next, _slices.AsSpan(0, 1));
            }
            var triangles = d.Meshlets.Cpu?.Triangles.Length ?? 0;
            cmd.BindIndexBuffer(new BufferSlice(d.Meshlets.Buffer, d.Meshlets.IndexOffset, triangles * 3 * sizeof(uint)), IndexFormat.UInt32);
            list.SetDrawRecord(d.Record);
            var max = d.Meshlets.Count * d.Rows;
            list.DrawIndexedIndirectCount(new BufferSlice(_args, command * 4, max * CommandWords * 4), new BufferSlice(_args, (first + slot) * 4, 4), max);
            slot++;
            command += max * CommandWords;
        }
    }

    /// <summary>
    /// Takes <paramref name="words"/> words of the frame's indirect arguments, the first <paramref name="counts"/> of them
    /// zeroed (the draw counts the kernel adds to); the buffer grows (a new one) when the frame needs more.
    /// </summary>
    private int ReserveArgs(int words, int counts)
    {
        var device = _device!;
        if (_argsFrame != device.Frame)
        {
            _argsFrame = device.Frame;
            _argsUsed = 0;
        }
        if (_args.IsNull || _argsUsed + words > _argsWords)
        {
            if (!_args.IsNull) device.Destroy(_args); // freed once the frames naming it have run
            _argsWords = Math.Max(65536, (_argsUsed + words) * 2);
            _args = device.CreateBuffer(new BufferDesc(_argsWords * 4, BufferUsage.Storage | BufferUsage.Indirect, Name: "meshlet commands"));
            _argsAddress = _v2!.Device2.DeviceAddressOf(_args);
            _argsUsed = 0;
        }
        var first = _argsUsed;
        _argsUsed += words;
        for (var at = 0; at < counts; at += Zeros.Length / 4)
            _cmd!.UpdateBuffer(_args, (first + at) * 4, Zeros.AsSpan(0, Math.Min(Zeros.Length, (counts - at) * 4)));
        return first;
    }

    /// <summary>Frees the fallback's arguments and kernel (shutdown, or another device).</summary>
    private void UnloadFallback()
    {
        if (!_args.IsNull && GpuInterop.HasDevice) GpuInterop.Device.Destroy(_args);
        if (!_cullShader.IsNull && GpuInterop.HasDevice) GpuInterop.Device.Destroy(_cullShader);
        MeshletCullKernel = default;
        _args = default;
        _argsWords = _argsUsed = 0;
        _argsFrame = -1;
        _culled.Clear();
    }
}

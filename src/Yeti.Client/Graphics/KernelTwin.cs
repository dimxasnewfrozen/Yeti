using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Yeti.Backend;

namespace Yeti.Graphics;

/// <summary>
/// The v2 twin of an engine compute kernel on the full tier (M23 A6d): the same GLSL compiled against shader interface v2,
/// dispatched with one draw record (the kernel's uniforms copied from its v1 block, its textures, buffers and storage
/// images as heap indices) named by two push-constant words. In the frame recorder's graph compute passes the render
/// graph orders the dispatch after the passes that wrote what it reads (declared through the heap uses) and before the
/// passes that read what it writes (the compute pass's declared writes); there are no storage slots, uniform pushes or
/// per-dispatch descriptor sets, and the SDL3 toolchain's read-only image rewrite doesn't apply.
/// </summary>
internal sealed class KernelTwin
{
    private readonly RecordArena _arena;
    private readonly byte[] _record;
    private readonly byte[] _push = new byte[PushConstants.Bytes];
    private readonly HeapUse[] _uses = new HeapUse[LitInterface2.Units + BatchInterface2.KernelSlots];
    private readonly int _offTextures, _offBuffers, _offImages;

    private KernelTwin(GpuShader shader, GpuComputePipeline pipeline, V2DrawInterface family, ShaderReflection v1)
    {
        Shader = shader;
        Pipeline = pipeline;
        Family = family;
        Copy = new BlockTranscoder(family.Layout, v1, family.FromBlock);
        SamplerUnits = [.. family.Samplers!.Select(v1.FindTexture)];
        _arena = new RecordArena(family.Layout.Size, BatchInterface2.RecordsPerSlice);
        _record = new byte[family.Layout.Size];
        _offTextures = family.Layout.OffsetOf("yetiTextures");
        _offBuffers = family.Layout.OffsetOf("yetiBuffers");
        _offImages = family.Layout.OffsetOf("yetiImages");
    }

    /// <summary>The v2 kernel.</summary>
    public GpuShader Shader { get; }

    /// <summary>Its compute pipeline.</summary>
    public GpuComputePipeline Pipeline { get; }

    /// <summary>Its record family (<see cref="BatchInterface2.KernelFamily"/>).</summary>
    public V2DrawInterface Family { get; }

    /// <summary>The copy of the v1 kernel's uniform values into a record.</summary>
    public BlockTranscoder Copy { get; }

    /// <summary>The v1 unit of each sampler slot (the v1 kernel's reflection; -1: it doesn't read it).</summary>
    public int[] SamplerUnits { get; }

    /// <summary>Dispatches made (tests, stats).</summary>
    public int Dispatches { get; private set; }

    /// <summary>
    /// Compiles the v2 twin of the engine kernel <paramref name="file"/> (as written: its v2 branch) on
    /// <paramref name="device"/> at the full tier, planned from <paramref name="v1"/> (the v1 kernel's reflection). Null on
    /// other tiers, while <paramref name="offVariable"/> or <c>YETI_DEBUG_NO_V2</c> is set, or when it fails (logged): the
    /// kernel then dispatches on the v1 path. <paramref name="include"/> resolves the kernel's own includes as its v1
    /// compile does (M23b B5a; <see cref="BatchInterface2.KernelFamily"/>).
    /// </summary>
    public static KernelTwin? Create(IGpuDevice device, string file, ShaderReflection v1, ILogger? log, string offVariable = BatchInterface2.NoV2PostVariable,
        Func<string, string?>? include = null)
    {
        if (device is not IGpuDevice2 { Caps2.IsFull: true } device2 || LitInterface2.V2Off(offVariable)) return null;
        V2DrawInterface family;
        try
        {
            family = BatchInterface2.KernelFamily(file, include);
        }
        catch (NotSupportedException e)
        {
            log?.LogWarning("The kernel {Kernel} has no v2 form; it dispatches on the v1 path. {Message}", file, e.Message);
            return null;
        }
        var result = device2.CreateComputeShader2(new ComputeShaderDesc2(LitShader.ReadResourceRaw(file), file + " (v2)", "", family.Include));
        if (!result.Ok)
        {
            log?.LogWarning("The v2 variant of the kernel {Kernel} failed to compile; it dispatches on the v1 path. {Log}", file, result.Log);
            return null;
        }
        return new KernelTwin(result.Shader, device2.GetComputePipeline2(new ComputePipelineDesc(result.Shader)), family, v1);
    }

    /// <summary>
    /// One dispatch in the open compute pass on <paramref name="list"/>: the record of the v1 kernel's
    /// <paramref name="block"/> values, <paramref name="textures"/> (by v1 unit) and <paramref name="storage"/> (by v1
    /// slot: buffers and storage images), the reads declared to the graph (everything but <paramref name="writes"/>, which
    /// the pass declared), then <paramref name="x"/> × <paramref name="y"/> × <paramref name="z"/> groups.
    /// </summary>
    public void Dispatch(ICommandList cmd, ICommandListV2 list, ReadOnlySpan<byte> block, ReadOnlySpan<TextureBinding> textures,
        ReadOnlySpan<StorageBinding> storage, ReadOnlySpan<StorageBinding> writes, int x, int y, int z, long frame) =>
        Record(cmd, list, block, textures, storage, writes, frame, []).Dispatch(x, y, z);

    /// <summary>
    /// <see cref="Dispatch(ICommandList, ICommandListV2, ReadOnlySpan{byte}, ReadOnlySpan{TextureBinding}, ReadOnlySpan{StorageBinding}, ReadOnlySpan{StorageBinding}, int, int, int, long)"/>
    /// with <paramref name="extra"/> in push words 2 and on (M23b B5a: a sampler's heap index, a pass parameter).
    /// </summary>
    public void Dispatch(ICommandList cmd, ICommandListV2 list, ReadOnlySpan<byte> block, ReadOnlySpan<TextureBinding> textures,
        ReadOnlySpan<StorageBinding> storage, ReadOnlySpan<StorageBinding> writes, int x, int y, int z, long frame, ReadOnlySpan<uint> extra) =>
        Record(cmd, list, block, textures, storage, writes, frame, extra).Dispatch(x, y, z);

    /// <summary>
    /// <see cref="Dispatch(ICommandList, ICommandListV2, ReadOnlySpan{byte}, ReadOnlySpan{TextureBinding}, ReadOnlySpan{StorageBinding}, ReadOnlySpan{StorageBinding}, int, int, int, long)"/>
    /// with the group counts read from <paramref name="args"/> (M23b B5a: the GPU particles' indirect dispatches).
    /// </summary>
    public void DispatchIndirect(ICommandList cmd, ICommandListV2 list, ReadOnlySpan<byte> block, ReadOnlySpan<TextureBinding> textures,
        ReadOnlySpan<StorageBinding> storage, ReadOnlySpan<StorageBinding> writes, BufferSlice args, long frame) =>
        Record(cmd, list, block, textures, storage, writes, frame, []).DispatchIndirect(args);

    private ICommandList Record(ICommandList cmd, ICommandListV2 list, ReadOnlySpan<byte> block, ReadOnlySpan<TextureBinding> textures,
        ReadOnlySpan<StorageBinding> storage, ReadOnlySpan<StorageBinding> writes, long frame, ReadOnlySpan<uint> extra)
    {
        var device = list.Device2;
        var record = _record.AsSpan();
        record.Clear();
        Copy.Copy(block, record);
        var slots = MemoryMarshal.Cast<byte, int>(record.Slice(_offTextures, LitInterface2.Units * 4));
        var uses = 0;
        for (var k = 0; k < SamplerUnits.Length; k++)
            foreach (var t in textures)
            {
                if (t.Unit != SamplerUnits[k] || t.Texture.IsNull) continue;
                slots[k] = (int)device.CombinedHeapIndexOf(t.Texture, t.Sampler).Value;
                _uses[uses++] = HeapUse.Sampled(t.Texture);
            }
        var buffers = MemoryMarshal.Cast<byte, int>(record.Slice(_offBuffers, BatchInterface2.KernelSlots * 4));
        var images = MemoryMarshal.Cast<byte, int>(record.Slice(_offImages, BatchInterface2.KernelSlots * 4));
        foreach (var s in storage)
        {
            if ((uint)s.Slot >= BatchInterface2.KernelSlots) continue;
            var written = false;
            foreach (var w in writes) written |= w.Texture == s.Texture && w.Buffer == s.Buffer;
            if (!s.Buffer.IsNull)
            {
                buffers[s.Slot] = (int)device.HeapIndexOf(s.Buffer).Value;
                if (!written) _uses[uses++] = HeapUse.Read(s.Buffer);
            }
            else if (!s.Texture.IsNull)
            {
                images[s.Slot] = (int)device.HeapIndexOf(s.Texture).Value;
                if (!written) _uses[uses++] = HeapUse.Sampled(s.Texture);
            }
        }
        if (uses > 0) list.UseHeap(_uses.AsSpan(0, uses));
        var r = _arena.Write(cmd, device, frame, record);
        var push = MemoryMarshal.Cast<byte, uint>(_push.AsSpan());
        r.Push(push); // a kernel follows the record's address
        extra.CopyTo(push[2..]);
        cmd.BindComputePipeline(Pipeline);
        list.PushConstants(_push.AsSpan(0, LitInterface2.PushBytes + extra.Length * 4));
        Dispatches++;
        return cmd;
    }

    /// <summary>Destroys the v2 kernel (its pipeline goes with it).</summary>
    public void Release(IGpuDevice device) => device.Destroy(Shader);
}

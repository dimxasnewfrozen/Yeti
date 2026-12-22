using Yeti.Backend;

namespace Yeti.Client.Tests.Graph;

/// <summary>Shared caps, descriptions and a recording full-tier device for the render graph tests (M23 A4, D-077).</summary>
internal static class GraphTestKit
{
    public static readonly GpuCaps2 Full = new(GpuTier.Full,
        GpuFeatures2.Compute | GpuFeatures2.StorageBuffers | GpuFeatures2.IndirectDraws | GpuFeatures2.Textures3D | GpuFeatures2.Blit
        | GpuFeatures2.DepthReadOnlySampling | GpuFeatures2.Timestamps, 16384, 8, 256, 2, PushConstants.Bytes);

    /// <summary>SDL3-like v1 caps: compute, storage, indirect and 3D; no timestamps.</summary>
    public static readonly GpuCaps Sdl3Caps = new(8192, 8, TimestampQueries: false, SamplerObjects: true, FramesInFlight: 2, DebugGroups: true,
        Compute: true, StorageBuffers: true, IndirectDraws: true, Textures3D: true);

    public static readonly GpuCaps2 Portable = GpuCaps2.Portable(Sdl3Caps);

    /// <summary>The full tier with acceleration structures and ray queries (M23b B1).</summary>
    public static readonly GpuCaps2 FullRayQuery = Full with { Features = Full.Features | GpuFeatures2.RayQuery };

    /// <summary>The full tier with variable-rate shading (M23b B4): 16-pixel tiles, every rate, MIN/MAX combiners.</summary>
    public static readonly GpuCaps2 FullVrs = Full with
    {
        Features = Full.Features | GpuFeatures2.VariableRateShading,
        ShadingRateTexelSize = 16,
        ShadingRates = ShadingRateSet.All,
        ShadingRateMinMax = true,
    };

    /// <summary>GL 3.3-like: no compute or storage.</summary>
    public static readonly GpuCaps2 Gl = GpuCaps2.Portable(new GpuCaps(8192, 8, TimestampQueries: true, SamplerObjects: true, FramesInFlight: 1, DebugGroups: true));

    public static TextureDesc Target(string name, int size = 64, TextureFormat format = TextureFormat.Rgba8, int samples = 1) =>
        new(size, size, format, TextureUsage.Sampled | TextureUsage.RenderTarget, SampleCount: samples, Name: name);

    public static TextureDesc DepthTarget(string name, int size = 64) =>
        new(size, size, TextureFormat.Depth24, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: name);

    public static bool Has(this RenderGraph graph, GraphRule rule)
    {
        foreach (var e in graph.Errors)
            if (e.Rule == rule) return true;
        return false;
    }

    /// <summary>The barriers before <paramref name="pass"/> on <paramref name="physical"/>.</summary>
    public static List<GraphBarrier> On(this RenderGraph graph, int pass, int physical)
    {
        var list = new List<GraphBarrier>();
        foreach (var b in graph.BarriersBefore(pass))
            if (b.Resource == physical) list.Add(b);
        return list;
    }
}

/// <summary>
/// A full-tier v2 device for tests with no GPU: resources and frames come from a <see cref="RecordingDevice"/>, and every
/// v2 call is logged as a line (barriers with their resolved handles, passes, timestamps, labels).
/// </summary>
internal sealed class RecordingDevice2 : IGpuDevice2
{
    private readonly Encoder _encoder;

    public RecordingDevice2(RecordingDevice v1)
    {
        Recording = v1;
        _encoder = new Encoder(this);
    }

    public RecordingDevice Recording { get; }

    public IGpuDevice V1 => Recording;

    public GpuCaps2 Caps2 { get; init; } = GraphTestKit.Full;

    public GpuConventions2 Conventions2 => GpuConventions2.Full;

    public List<string> Log { get; } = [];

    public List<GraphBarrier> Recorded { get; } = [];

    public ReadOnlySpan<GpuTimestamp> CompletedTimestamps => Recording.CompletedTimestamps;

    public void Barriers(ReadOnlySpan<GraphBarrier> barriers)
    {
        foreach (var b in barriers)
        {
            Recorded.Add(b);
            Log.Add($"barrier {(b.IsBuffer ? $"buffer {b.Buffer.Value}" : $"texture {b.Texture.Value}")} {b.From}->{b.To}");
        }
    }

    public ICommandEncoder BeginRender(in GraphRenderPass pass)
    {
        Log.Add($"render {pass.Name} {pass.ColorCount} {pass.Color0.Load} depth {pass.Depth.Load}{(pass.Depth.ReadOnly ? " read-only" : "")} {pass.Width}x{pass.Height}{(pass.V1Conventions ? " v1" : "")}"
            + (pass.ShadingRate.IsNull ? "" : $" rates {pass.ShadingRate.Value}"));
        return _encoder;
    }

    public void EndRender() => Log.Add("end render");

    public ICommandEncoder BeginCompute(in GraphComputePass pass)
    {
        Log.Add($"compute {pass.Name} writes {pass.Writes.Length} dependent {pass.DependentDispatches}");
        return _encoder;
    }

    public void EndCompute() => Log.Add("end compute");

    public ICommandEncoder BeginCopy(string? name)
    {
        Log.Add($"copy {name}");
        return _encoder;
    }

    public void EndCopy() => Log.Add("end copy");

    /// <summary>The window's back buffer the device hands the graph (M23 A6b); none by default (the window's passes stay islands).</summary>
    public (GpuTexture Color, GpuTexture Depth) Window { get; set; }

    public bool TryGetWindowTargets(out GpuTexture color, out GpuTexture depth)
    {
        (color, depth) = Window;
        return !color.IsNull;
    }

    public ICommandList BeginIsland(string? name)
    {
        Log.Add($"island {name}");
        return Recording;
    }

    public void EndIsland() => Log.Add("end island");

    public void Timestamp(int query) => Log.Add($"timestamp {query}");

    public void PushLabel(string name) => Log.Add($"label {name}");

    public void PopLabel() => Log.Add("end label");

    public HeapIndex HeapIndexOf(GpuTexture texture) => new((uint)GpuHandle.Index(texture.Value));

    public HeapIndex HeapIndexOf(GpuBuffer buffer) => new((uint)GpuHandle.Index(buffer.Value));

    public HeapIndex HeapIndexOf(GpuSampler sampler) => new(sampler.Value);

    /// <summary>M23b B0a: a texture's own sampling is its texture slot; another sampler gives a distinct, predictable slot.</summary>
    public HeapIndex CombinedHeapIndexOf(GpuTexture texture, GpuSampler sampler = default) =>
        sampler.IsNull ? HeapIndexOf(texture) : new(HeapIndexOf(texture).Value | (sampler.Value + 1) << 20);

    /// <summary>M24 A7: whole mips copied between live textures, checked like the native device does.</summary>
    public void UploadMips(GpuTexture source, int sourceLevel, GpuTexture destination, int destinationLevel, int levels)
    {
        var (from, to) = (Recording.Describe(source), Recording.Describe(destination));
        if (from.Format != to.Format || sourceLevel + levels > from.MipLevels || destinationLevel + levels > to.MipLevels
            || TextureFormats.LevelSize(from.Width, from.Height, sourceLevel) != TextureFormats.LevelSize(to.Width, to.Height, destinationLevel))
            throw new ArgumentException($"UploadMips {from} {sourceLevel} to {to} {destinationLevel}, {levels} levels.");
        Log.Add($"mips {sourceLevel} to {destinationLevel}, {levels} levels");
    }

    public ulong DeviceAddressOf(GpuBuffer buffer) => 0;

    // ---- M23b B1: acceleration structures, faked: each has a recording-device buffer standing for its storage.

    private readonly List<(AccelerationStructureDesc Desc, GpuBuffer Storage, bool Compacted)> _structures = [];

    public GpuAccelerationStructure CreateAccelerationStructure(in AccelerationStructureDesc desc)
    {
        if (!Caps2.Has(GpuFeatures2.RayQuery)) throw new NotSupportedException("no acceleration structures");
        if (desc.Error() is { } error) throw new ArgumentException(error, nameof(desc));
        var storage = Recording.CreateBuffer(new BufferDesc(256, BufferUsage.Storage, Name: desc.Name));
        _structures.Add((desc, storage, false));
        return new GpuAccelerationStructure((uint)_structures.Count);
    }

    public void Destroy(GpuAccelerationStructure structure) => Log.Add($"destroy structure {structure.Value}");

    public GpuBuffer StorageOf(GpuAccelerationStructure structure) =>
        structure.IsNull || structure.Value > _structures.Count ? default : _structures[(int)structure.Value - 1].Storage;

    public ReadOnlySpan<AccelerationStructureGeometry> GeometriesOf(GpuAccelerationStructure structure) =>
        structure.IsNull || structure.Value > _structures.Count ? [] : _structures[(int)structure.Value - 1].Desc.Geometries ?? [];

    public ulong DeviceAddressOf(GpuAccelerationStructure structure) => structure.IsNull ? 0 : 0x1000UL * structure.Value;

    public AccelerationStructureInfo Describe(GpuAccelerationStructure structure)
    {
        var (desc, _, compacted) = _structures[(int)structure.Value - 1];
        return new AccelerationStructureInfo(desc.Level, compacted ? 128UL : 256UL, 64, 64, desc.MaxInstances, compacted, true);
    }

    /// <summary>Whether <see cref="TryCompact"/> succeeds (tests flip it once the "GPU" has finished a build).</summary>
    public bool CompactionReady { get; set; }

    public bool TryCompact(GpuAccelerationStructure structure)
    {
        var entry = _structures[(int)structure.Value - 1];
        if (!CompactionReady || entry.Compacted) return false;
        _structures[(int)structure.Value - 1] = entry with { Compacted = true };
        return true;
    }

    /// <summary>The v2 programs made (M23 A6c: the recording device compiles nothing; a v2 program is an empty v1 one).</summary>
    public HashSet<GpuShader> Programs2 { get; } = [];

    public ShaderResult CreateShader2(in ShaderDesc2 desc)
    {
        var result = Recording.CreateShader(new ShaderDesc("void main() {}", "void main() {}", desc.Name));
        Programs2.Add(result.Shader);
        return result;
    }

    /// <summary>M23b B0: a v2 kernel is an empty v1 kernel here (the meshlet fallback's cull kernel in recording tests).</summary>
    public ShaderResult CreateComputeShader2(in ComputeShaderDesc2 desc)
    {
        var result = Recording.CreateComputeShader(new ComputeShaderDesc("#version 450\nlayout(local_size_x = 64) in;\nvoid main() {}\n", desc.Name));
        Programs2.Add(result.Shader);
        return result;
    }

    public GpuPipeline GetPipeline2(in PipelineDesc desc) =>
        Programs2.Contains(desc.Shader) ? Recording.GetPipeline(desc) : throw new ArgumentException("GetPipeline2 needs a v2 program.", nameof(desc));

    public GpuComputePipeline GetComputePipeline2(in ComputePipelineDesc desc) =>
        Programs2.Contains(desc.Shader) ? Recording.GetComputePipeline(desc) : throw new ArgumentException("GetComputePipeline2 needs a v2 kernel.", nameof(desc));

    private sealed class Encoder(RecordingDevice2 owner) : ICommandEncoder
    {
        public GpuTier Tier => GpuTier.Full;
        public BufferSlice Transient(int bytes, BufferUsage usage, out Span<byte> data) => owner.Recording.Transient(bytes, usage, out data);
        public void SetViewport(in RectI viewport, float minDepth = 0, float maxDepth = 1) => owner.Log.Add($"viewport {viewport}");
        public void SetScissor(in RectI? scissor) => owner.Log.Add($"scissor {scissor}");
        public void ClearRect(in RectI rect, Color? color, float? depth) => owner.Log.Add($"clear {rect}");
        public void BindPipeline(GpuPipeline pipeline) => owner.Log.Add("pipeline");
        public void BindVertexBuffers(int firstSlot, ReadOnlySpan<BufferSlice> buffers) => owner.Log.Add("vertices");
        public void BindIndexBuffer(BufferSlice buffer, IndexFormat format) => owner.Log.Add("indices");
        public void BindTextures(ReadOnlySpan<TextureBinding> textures) => owner.Log.Add($"textures {textures.Length}");
        public void BindStorage(ReadOnlySpan<StorageBinding> storage) => owner.Log.Add($"storage {storage.Length}");
        public void PushUniforms(UniformBlock block) => owner.Log.Add("uniforms");
        public void PushConstants(ReadOnlySpan<byte> data, int offset = 0) => owner.Log.Add($"push {offset} {data.Length} {Convert.ToHexString(data)}");
        public void SetFrameConstants(in FrameConstants constants) => owner.Log.Add("frame constants");
        public void SetViewConstants(ReadOnlySpan<byte> data) => owner.Log.Add($"view {Convert.ToHexString(data)}");
        public void SetDrawRecord(BufferSlice record) => owner.Log.Add($"record {record.Buffer.Value} {record.Offset} {record.Size}");
        public void UseHeap(ReadOnlySpan<HeapUse> uses) => owner.Log.Add($"heap {uses.Length}");
        public void Draw(int vertexCount, int instanceCount = 1, int firstVertex = 0, int firstInstance = 0) => owner.Log.Add("draw");
        public void DrawIndexed(int indexCount, int instanceCount = 1, int firstIndex = 0, int baseVertex = 0, int firstInstance = 0) => owner.Log.Add("draw indexed");
        public void DrawIndirect(BufferSlice args, int drawCount = 1) => owner.Log.Add("draw indirect");
        public void DrawIndexedIndirect(BufferSlice args, int drawCount = 1) => owner.Log.Add("draw indexed indirect");
        public void DrawMeshTasks(int groupsX, int groupsY = 1, int groupsZ = 1) => owner.Log.Add($"draw mesh tasks {groupsX}x{groupsY}x{groupsZ}");

        public void SetShadingRate(ShadingRate rate, ShadingRateCombiner combiner = ShadingRateCombiner.Max) => owner.Log.Add($"shading rate {rate.Size().Width}x{rate.Size().Height} {combiner}");
        public void DrawIndexedIndirectCount(BufferSlice args, BufferSlice count, int maxDraws) =>
            owner.Log.Add($"draw indexed indirect count {args.Buffer.Value} {count.Buffer.Value}@{count.Offset} max {maxDraws}");
        public void BindComputePipeline(GpuComputePipeline pipeline) => owner.Log.Add("compute pipeline");
        public void BuildBottomLevel(GpuAccelerationStructure structure, bool update = false) => owner.Log.Add($"build bottom {structure.Value}{(update ? " update" : "")}");
        public void BuildTopLevel(GpuAccelerationStructure structure, BufferSlice instances, int count, bool update = false) =>
            owner.Log.Add($"build top {structure.Value} {count}{(update ? " update" : "")}");
        public void Dispatch(int groupsX, int groupsY = 1, int groupsZ = 1) => owner.Log.Add("dispatch");
        public void DispatchIndirect(BufferSlice args) => owner.Log.Add("dispatch indirect");
        public void CopyTexture(in TextureCopy copy) => owner.Log.Add("copy texture");
        public void BlitTexture(GpuTexture source, in RectI sourceRect, GpuTexture destination, in RectI destinationRect, Filter filter, bool flipY) =>
            owner.Log.Add($"blit flip {flipY}");
    }
}

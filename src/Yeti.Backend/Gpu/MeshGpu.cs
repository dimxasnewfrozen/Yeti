namespace Yeti.Backend;

/// <summary>
/// The device side of a mesh (M19 S4): one buffer per attribute stream in raylib's non-interleaved layout and an index
/// buffer (16- or 32-bit), which the client's mesh drawing binds through <see cref="Layout"/> (or
/// <see cref="InstancedLayout"/>) and <see cref="Bind"/>.
/// </summary>
internal sealed class MeshGpu
{
    /// <summary>raylib's vertex stream slots: position, texcoord, normal, colour, tangent, texcoord2.</summary>
    public const int StreamSlots = 6;

    /// <summary>Bytes per instance in <see cref="InstanceStream"/>: the model matrix (64), the RGBA8 tint (4) and the bone offset (4).</summary>
    public const int InstanceStride = 72;

    /// <summary>Bytes per vertex of <see cref="BoneStream"/>.</summary>
    public const int BoneStride = 20;

    /// <summary>The stream buffers by raylib slot (0 position, 1 texcoord, 2 normal, 3 colour, 4 tangent, 5 texcoord2); null when absent.</summary>
    public readonly GpuBuffer[] Streams = new GpuBuffer[StreamSlots];

    /// <summary>The index buffer, or null for a non-indexed mesh.</summary>
    public GpuBuffer Indices;

    /// <summary>The index type: 16-bit for raylib's meshes, 32-bit for meshes of more than 65,535 vertices (S7a).</summary>
    public IndexFormat IndexFormat = IndexFormat.UInt16;

    /// <summary>How densely the mesh's UVs pack a texture (M24 A7, texture streaming: the client measures it when it first needs it); NaN until then, 0 without usable UVs.</summary>
    public float UvDensity = float.NaN;

    private VertexLayout? _layout, _instanced, _skinned, _skinnedInstanced;

    /// <summary>The per-instance stream after a mesh's streams: the model matrix at 10..13, the tint at 14, the bone offset at 15.</summary>
    public static readonly VertexStream InstanceStream = new(InstanceStride, true,
        new VertexAttribute(AttributeLocations.InstanceTransform, VertexFormat.Float4, 0),
        new VertexAttribute(AttributeLocations.InstanceTransform + 1, VertexFormat.Float4, 16),
        new VertexAttribute(AttributeLocations.InstanceTransform + 2, VertexFormat.Float4, 32),
        new VertexAttribute(AttributeLocations.InstanceTransform + 3, VertexFormat.Float4, 48),
        new VertexAttribute(AttributeLocations.InstanceColor, VertexFormat.UByte4Norm, 64),
        new VertexAttribute(AttributeLocations.InstanceBoneOffset, VertexFormat.Float, 68));

    /// <summary>
    /// GPU skinning's per-vertex bone stream (S7c), after the mesh's streams in skinned layouts: raylib's u8×4 bone
    /// indices at location 6 (read as floats 0..255), then its float×4 weights at location 7, interleaved.
    /// </summary>
    public static readonly VertexStream BoneStream = new(BoneStride, false,
        new VertexAttribute(AttributeLocations.BoneIndices, VertexFormat.UByte4, 0),
        new VertexAttribute(AttributeLocations.BoneWeights, VertexFormat.Float4, 4));

    /// <summary>The bone stream GPU skinning added, or null.</summary>
    public GpuBuffer Bones;

    /// <summary>Vertices and indices.</summary>
    public int VertexCount, IndexCount;

    /// <summary>Whether the streams are rewritten often (CPU skinning).</summary>
    public bool Dynamic;

    /// <summary>The mesh's meshlet buffer on the native full tier (M23 A7, D-077), or null: it draws through the classic path only.</summary>
    public MeshletGpu? Meshlets;

    /// <summary>The mesh's geometry in the ray-tracing scene (M23b B1, D-077), made when an instance of it first enters the scene; or null.</summary>
    public RayTracingGeometry? RayTracing;

    /// <summary>The attribute format of raylib slot <paramref name="slot"/>.</summary>
    public static VertexFormat SlotFormat(int slot) => slot switch
    {
        0 or 2 => VertexFormat.Float3,
        1 or 5 => VertexFormat.Float2,
        3 => VertexFormat.UByte4Norm,
        _ => VertexFormat.Float4,
    };

    /// <summary>
    /// The vertex layout of the present streams, in slot order (stream i of the layout is the i-th present slot). Made
    /// on first use and kept: set <see cref="Streams"/> before drawing.
    /// </summary>
    public VertexLayout Layout => _layout ??= MakeLayout(false, false);

    /// <summary><see cref="Layout"/> followed by <see cref="InstanceStream"/> (instanced draws).</summary>
    public VertexLayout InstancedLayout => _instanced ??= MakeLayout(true, false);

    /// <summary><see cref="Layout"/> followed by <see cref="BoneStream"/> (GPU-skinned draws; needs <see cref="Bones"/>).</summary>
    public VertexLayout SkinnedLayout => _skinned ??= MakeLayout(false, true);

    /// <summary><see cref="SkinnedLayout"/> followed by <see cref="InstanceStream"/> (skinned instancing: the bone offset per instance).</summary>
    public VertexLayout SkinnedInstancedLayout => _skinnedInstanced ??= MakeLayout(true, true);

    /// <summary>The layout of a draw: plain or instanced, with or without the bone stream.</summary>
    public VertexLayout LayoutFor(bool instanced, bool skinned) =>
        skinned ? instanced ? SkinnedInstancedLayout : SkinnedLayout : instanced ? InstancedLayout : Layout;

    private VertexLayout MakeLayout(bool instanced, bool skinned)
    {
        var streams = new List<VertexStream>(StreamSlots + 2);
        for (var slot = 0; slot < Streams.Length; slot++)
            if (!Streams[slot].IsNull) streams.Add(new VertexStream(0, false, new VertexAttribute(slot, SlotFormat(slot))));
        if (skinned) streams.Add(BoneStream);
        if (instanced) streams.Add(InstanceStream);
        return new VertexLayout([.. streams]);
    }

    /// <summary>
    /// Fills <paramref name="slices"/> with the present streams in <see cref="Layout"/> order, then the bone stream when
    /// <paramref name="skinned"/> (<see cref="SkinnedLayout"/> order); returns how many.
    /// </summary>
    public int Bind(Span<BufferSlice> slices, bool skinned = false)
    {
        var n = 0;
        for (var slot = 0; slot < Streams.Length; slot++)
            if (!Streams[slot].IsNull)
                slices[n++] = new BufferSlice(Streams[slot], 0, VertexCount * SlotFormat(slot).Size());
        if (skinned) slices[n++] = new BufferSlice(Bones, 0, VertexCount * BoneStride);
        return n;
    }
}

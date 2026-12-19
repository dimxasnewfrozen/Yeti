using System.Numerics;
using System.Runtime.InteropServices;
using Raylib_cs;
using Yeti.Backend;

namespace Yeti.Graphics;

/// <summary>
/// The GPU side of skinning: the per-frame bone texture every skinned draw reads (texture unit
/// <see cref="BoneSlot"/>), and the bone index/weight stream added once to each shared model mesh. Main thread only.
/// </summary>
/// <remarks>
/// M19 S7c (D-073): the bone matrices are gathered in PostUpdate (<see cref="Add"/>, <see cref="Stage"/>) and uploaded
/// once per frame in <see cref="Flush"/>, through the frame's command list before its first render pass.
/// </remarks>
internal sealed unsafe class GpuSkinning(LitShader lit)
{
    /// <summary>The texture unit of the bone texture: the last one below the shadow atlases (14, 15).</summary>
    public const int BoneSlot = 13;

    /// <summary>raylib's attribute locations for bone indices and weights (<c>shader-location = 6/7</c>).</summary>
    public const uint IndicesLocation = 6, WeightsLocation = 7;

    private const int GlFloat = 0x1406, GlUnsignedByte = 0x1401;

    private Vector4[] _staging = new Vector4[BoneTextureLayout.MinRows * BoneTextureLayout.Width];
    private int _used;
    private GpuTexture _texture;
    private uint _textureId;
    private int _rows;
    private bool _warnedFull, _pending;

    public LitShader Lit => lit;

    /// <summary>The bone texture's GL id, 0 before the first upload (transitional: raylib's shadow passes bind it).</summary>
    public uint Texture => _textureId;

    /// <summary>The bone texture on the device (null before the first upload); device draws bind it to <see cref="BoneSlot"/>.</summary>
    public GpuTexture Handle => _texture;

    /// <summary>The frame counter of the last <see cref="Stage"/>; offsets handed out before it are valid until the next <see cref="Begin"/>.</summary>
    public long Frame { get; private set; } = -1;

    /// <summary>Bone matrices in this frame's texture.</summary>
    public int Used => _used;

    /// <summary>Called once when the bone texture is full (with the capacity), to warn.</summary>
    public Action<int>? Full { get; set; }

    /// <summary>Starts a frame's bone matrices.</summary>
    public void Begin() => _used = 0;

    /// <summary>
    /// Copies <paramref name="rows"/> (<see cref="SkinningMath.RowsPerBone"/> per bone) into this frame's texture data
    /// and returns the first bone's index, or -1 when the texture is full (the entity then draws in its bind pose).
    /// </summary>
    public int Add(ReadOnlySpan<Vector4> rows)
    {
        var bones = rows.Length / SkinningMath.RowsPerBone;
        if (_used + bones > BoneTextureLayout.Capacity)
        {
            if (!_warnedFull) Full?.Invoke(BoneTextureLayout.Capacity);
            _warnedFull = true;
            return -1;
        }
        var start = _used * SkinningMath.RowsPerBone;
        var needed = start + rows.Length;
        if (needed > _staging.Length) Array.Resize(ref _staging, Math.Max(needed, _staging.Length * 2));
        rows.CopyTo(_staging.AsSpan(start));
        var offset = _used;
        _used += bones;
        return offset;
    }

    /// <summary>
    /// Ends this frame's bone matrices (PostUpdate, after skinning): the offsets <see cref="Add"/> handed out are valid
    /// for this frame's draws. The data reaches the device in <see cref="Flush"/>, at the start of the frame's rendering.
    /// </summary>
    public void Stage(long frame)
    {
        Frame = frame;
        _pending = _used > 0;
    }

    /// <summary>Whether <see cref="Stage"/> left bone matrices that <see cref="Flush"/> hasn't uploaded yet.</summary>
    public bool Pending => _pending;

    /// <summary>
    /// Uploads the staged bone matrices (the rows in use) into the RGBA32F bone texture, growing it when needed: once per
    /// frame, through the frame's command list before its first render pass (SDL3 allows no upload inside a pass; D-073),
    /// so every draw of the frame reads them. Does nothing when nothing is staged or it already ran this frame.
    /// </summary>
    public void Flush()
    {
        if (!_pending) return;
        _pending = false;
        var rows = BoneTextureLayout.RowsFor(_used);
        if (rows > _rows || _texture.IsNull)
        {
            GpuInterop.Destroy(_texture);
            // rlLoadTexture's sampling: nearest, repeat (texelFetch ignores it).
            _texture = GpuInterop.CreateTexture(BoneTextureLayout.Width, rows, TextureFormat.Rgba32F, default,
                new SamplerDesc(Filter.Nearest, Filter.Nearest), name: "bones");
            _textureId = GpuInterop.GlId(_texture);
            _rows = rows;
        }
        var used = BoneTextureLayout.RowsUsed(_used);
        // Whole rows: the tail of the last one is stale data no offset points into.
        var texels = used * BoneTextureLayout.Width;
        if (_staging.Length < texels) Array.Resize(ref _staging, texels);
        GpuInterop.Upload(_texture, new TextureRegion(0, 0, BoneTextureLayout.Width, used), MemoryMarshal.AsBytes(_staging.AsSpan(0, texels)));
    }

    /// <summary>Binds the bone texture to <see cref="BoneSlot"/> for raylib's draws (or unbinds it).</summary>
    public void Bind(bool on) => BindForRaylib(_texture, on);

    /// <summary>
    /// Binds <paramref name="bones"/> to <see cref="BoneSlot"/> through rlgl (or unbinds it), for a skinned draw that
    /// goes through raylib (the shadow passes until S7b, and fallbacks). Only while raylib holds the GL context.
    /// </summary>
    public static void BindForRaylib(GpuTexture bones, bool on)
    {
        var id = GpuInterop.GlId(bones);
        Rlgl.ActiveTextureSlot(BoneSlot);
        if (on && id != 0) Rlgl.EnableTexture(id);
        else Rlgl.DisableTexture();
        Rlgl.ActiveTextureSlot(0);
    }

    /// <summary>
    /// Adds a bone stream (<see cref="MeshGpu.BoneStream"/>: u8×4 indices at location <see cref="IndicesLocation"/>,
    /// float×4 weights at <see cref="WeightsLocation"/>, interleaved) to each of <paramref name="model"/>'s meshes that has
    /// bone data, once per model, at load time. The shared vertex positions stay the bind pose; the vertex shader deforms
    /// them. Device draws bind the stream through <see cref="MeshGpu.Bones"/>; the mesh's raylib VAO points at it too,
    /// for the draws still on raylib (the shadow passes until S7b).
    /// </summary>
    public static void EnsureBoneAttributes(ModelAsset model)
    {
        var buffers = model.Bones;
        if (buffers.Uploaded) return;
        var native = model.Native;
        buffers.Begin(native.MeshCount);
        var defaultShader = Rlgl.GetShaderIdDefault();
        for (var m = 0; m < native.MaterialCount; m++)
        {
            var id = native.Materials[m].Shader.Id;
            if (id != 0 && id != defaultShader) buffers.OwnShaders = true;
        }
        for (var i = 0; i < native.MeshCount; i++)
        {
            ref var mesh = ref native.Meshes[i];
            if (mesh.BoneIndices == null || mesh.BoneWeights == null || mesh.VaoId == 0 || mesh.VertexCount <= 0) continue;
            // raylib's streams (unsigned char[4] indices, float[4] weights per vertex), interleaved into one buffer.
            var data = Interleave(new ReadOnlySpan<byte>(mesh.BoneIndices, mesh.VertexCount * 4),
                new ReadOnlySpan<float>(mesh.BoneWeights, mesh.VertexCount * 4));
            var bones = GpuInterop.Device.CreateBuffer(new BufferDesc(data.Length, BufferUsage.Vertex, Name: "bones"), data);
            if (!Rlgl.EnableVertexArray(mesh.VaoId))
            {
                GpuInterop.Destroy(bones);
                continue;
            }
            Rlgl.EnableVertexBuffer(GpuInterop.GlId(bones));
            Rlgl.SetVertexAttribute(IndicesLocation, 4, GlUnsignedByte, false, MeshGpu.BoneStride, 0);
            Rlgl.EnableVertexAttribute(IndicesLocation);
            Rlgl.SetVertexAttribute(WeightsLocation, 4, GlFloat, false, MeshGpu.BoneStride, 4);
            Rlgl.EnableVertexAttribute(WeightsLocation);
            Rlgl.DisableVertexBuffer();
            Rlgl.DisableVertexArray();
            if (GpuInterop.TryGet(mesh.VaoId, out var gpu)) gpu.Bones = bones;
            buffers.Add(i, bones);
        }
    }

    /// <summary>
    /// The bone stream's bytes (<see cref="MeshGpu.BoneStride"/> per vertex): each vertex's four bone indices, then its
    /// four weights.
    /// </summary>
    public static byte[] Interleave(ReadOnlySpan<byte> indices, ReadOnlySpan<float> weights)
    {
        var vertices = Math.Min(indices.Length, weights.Length) / 4;
        var data = new byte[vertices * MeshGpu.BoneStride];
        var bytes = MemoryMarshal.AsBytes(weights);
        for (var v = 0; v < vertices; v++)
        {
            var at = v * MeshGpu.BoneStride;
            indices.Slice(v * 4, 4).CopyTo(data.AsSpan(at, 4));
            bytes.Slice(v * 16, 16).CopyTo(data.AsSpan(at + 4, 16));
        }
        return data;
    }

    /// <summary>Frees the bone texture. The model buffers go with their models (<see cref="ModelLoader.Unload"/>).</summary>
    public void Unload()
    {
        GpuInterop.Destroy(_texture);
        _texture = default;
        _textureId = 0;
        _rows = 0;
        _used = 0;
        _pending = false;
    }
}

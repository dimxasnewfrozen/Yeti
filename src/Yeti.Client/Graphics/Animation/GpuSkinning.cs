using System.Numerics;
using System.Runtime.InteropServices;
using Raylib_cs;
using Yeti.Backend;

namespace Yeti.Graphics;

/// <summary>
/// The GPU side of skinning: the per-frame bone texture every skinned draw reads (texture unit
/// <see cref="BoneSlot"/>), and the bone index/weight vertex buffers added once to each shared model mesh.
/// Main thread only.
/// </summary>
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
    private bool _warnedFull;

    public LitShader Lit => lit;

    /// <summary>The bone texture's GL id, 0 before the first upload (transitional: raylib binds it until S7c).</summary>
    public uint Texture => _textureId;

    /// <summary>The frame counter of the last upload; offsets handed out before it are valid until the next <see cref="Begin"/>.</summary>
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
    /// Uploads this frame's bone matrices (the rows in use) into the RGBA32F bone texture on the device, growing it when
    /// needed. Once per frame, before the draws that read it (through the frame's command list).
    /// </summary>
    public void Upload(long frame)
    {
        Frame = frame;
        if (_used == 0) return;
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

    /// <summary>Binds the bone texture to <see cref="BoneSlot"/> (or unbinds it).</summary>
    public void Bind(bool on)
    {
        Rlgl.ActiveTextureSlot(BoneSlot);
        if (on && _textureId != 0) Rlgl.EnableTexture(_textureId);
        else Rlgl.DisableTexture();
        Rlgl.ActiveTextureSlot(0);
    }

    /// <summary>
    /// Adds bone index and weight buffers to the VAO of each of <paramref name="model"/>'s meshes that has bone data,
    /// once per model. The shared vertex positions stay the bind pose; the vertex shader deforms them.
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
            // Device buffers (raylib: unsigned char[4] indices and float[4] weights per vertex), then pointed at by the
            // mesh's raylib VAO until the device draws meshes itself (S7c).
            var device = GpuInterop.Device;
            var indicesBytes = mesh.VertexCount * 4 * sizeof(byte);
            var weightsBytes = mesh.VertexCount * 4 * sizeof(float);
            var indices = device.CreateBuffer(new BufferDesc(indicesBytes, BufferUsage.Vertex, Name: "bone indices"), new ReadOnlySpan<byte>(mesh.BoneIndices, indicesBytes));
            var weights = device.CreateBuffer(new BufferDesc(weightsBytes, BufferUsage.Vertex, Name: "bone weights"), new ReadOnlySpan<byte>(mesh.BoneWeights, weightsBytes));
            if (!Rlgl.EnableVertexArray(mesh.VaoId))
            {
                GpuInterop.Destroy(indices);
                GpuInterop.Destroy(weights);
                continue;
            }
            Rlgl.EnableVertexBuffer(GpuInterop.GlId(indices));
            Rlgl.SetVertexAttribute(IndicesLocation, 4, GlUnsignedByte, false, 0, 0);
            Rlgl.EnableVertexAttribute(IndicesLocation);
            Rlgl.EnableVertexBuffer(GpuInterop.GlId(weights));
            Rlgl.SetVertexAttribute(WeightsLocation, 4, GlFloat, false, 0, 0);
            Rlgl.EnableVertexAttribute(WeightsLocation);
            Rlgl.DisableVertexBuffer();
            Rlgl.DisableVertexArray();
            buffers.Add(i, indices, weights);
        }
    }

    /// <summary>Frees the bone texture. The model buffers go with their models (<see cref="ModelLoader.Unload"/>).</summary>
    public void Unload()
    {
        GpuInterop.Destroy(_texture);
        _texture = default;
        _textureId = 0;
        _rows = 0;
        _used = 0;
    }
}

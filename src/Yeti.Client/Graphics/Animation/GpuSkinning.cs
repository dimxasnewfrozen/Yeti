using System.Numerics;
using Raylib_cs;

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
    private uint _texture;
    private int _rows;
    private bool _warnedFull;

    public LitShader Lit => lit;

    /// <summary>The bone texture's GL id, 0 before the first upload.</summary>
    public uint Texture => _texture;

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

    /// <summary>Uploads this frame's bone matrices (the rows in use), growing the texture when needed.</summary>
    public void Upload(long frame)
    {
        Frame = frame;
        if (_used == 0) return;
        var rows = BoneTextureLayout.RowsFor(_used);
        if (rows > _rows || _texture == 0)
        {
            if (_texture != 0) Rlgl.UnloadTexture(_texture);
            _texture = Rlgl.LoadTexture(null, BoneTextureLayout.Width, rows, PixelFormat.UncompressedR32G32B32A32, 1);
            _rows = _texture != 0 ? rows : 0;
            if (_texture == 0) return;
        }
        var used = BoneTextureLayout.RowsUsed(_used);
        // Whole rows: the tail of the last one is stale data no offset points into.
        var texels = used * BoneTextureLayout.Width;
        if (_staging.Length < texels) Array.Resize(ref _staging, texels);
        fixed (Vector4* data = _staging)
            Rlgl.UpdateTexture(_texture, 0, 0, BoneTextureLayout.Width, used, PixelFormat.UncompressedR32G32B32A32, data);
    }

    /// <summary>Binds the bone texture to <see cref="BoneSlot"/> (or unbinds it).</summary>
    public void Bind(bool on)
    {
        Rlgl.ActiveTextureSlot(BoneSlot);
        if (on && _texture != 0) Rlgl.EnableTexture(_texture);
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
            if (!Rlgl.EnableVertexArray(mesh.VaoId)) continue;
            byte* boneIndices = mesh.BoneIndices; // raylib: unsigned char[4] per vertex
            var indices = Rlgl.LoadVertexBuffer(boneIndices, mesh.VertexCount * 4 * sizeof(byte), false);
            Rlgl.SetVertexAttribute(IndicesLocation, 4, GlUnsignedByte, false, 0, 0);
            Rlgl.EnableVertexAttribute(IndicesLocation);
            var weights = Rlgl.LoadVertexBuffer(mesh.BoneWeights, mesh.VertexCount * 4 * sizeof(float), false);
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
        if (_texture != 0) Rlgl.UnloadTexture(_texture);
        _texture = 0;
        _rows = 0;
        _used = 0;
    }
}

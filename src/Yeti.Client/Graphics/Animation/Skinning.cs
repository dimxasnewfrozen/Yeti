using System.Numerics;
using System.Runtime.InteropServices;

namespace Yeti.Graphics;

/// <summary>How <see cref="Animator"/>s deform their models' vertices. See <see cref="Animators.Skinning"/>.</summary>
public enum SkinningMode
{
    /// <summary>
    /// In the vertex shader (the default): every animated entity shares its model's GPU buffers and only keeps its bone
    /// matrices; entities that share a model, shader and material draw with one instanced call per mesh.
    /// </summary>
    Gpu,

    /// <summary>
    /// On the CPU (raylib's skinning): each animated entity owns a skinned copy of its model's meshes, re-skinned and
    /// re-uploaded every frame its pose changes. Works with any shader; costs far more per character.
    /// </summary>
    Cpu,
}

/// <summary>
/// One bone's pose: translation, rotation and scale. The same memory layout as raylib's <c>Transform</c> (40 bytes), so
/// raylib's keyframe and bind poses are read in place.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct BonePose
{
    public Vector3 Translation;
    public Quaternion Rotation;
    public Vector3 Scale;

    public BonePose(Vector3 translation, Quaternion rotation, Vector3 scale)
    {
        Translation = translation;
        Rotation = rotation;
        Scale = scale;
    }

    public static BonePose Identity => new(Vector3.Zero, Quaternion.Identity, Vector3.One);

    /// <summary>Scale, then rotate, then translate (System.Numerics row-vector order).</summary>
    public readonly Matrix4x4 ToMatrix()
    {
        var m = Matrix4x4.CreateFromQuaternion(Rotation);
        m.M11 *= Scale.X; m.M12 *= Scale.X; m.M13 *= Scale.X;
        m.M21 *= Scale.Y; m.M22 *= Scale.Y; m.M23 *= Scale.Y;
        m.M31 *= Scale.Z; m.M32 *= Scale.Z; m.M33 *= Scale.Z;
        m.Translation = Translation;
        return m;
    }
}

/// <summary>
/// The pose side of GPU skinning, without raylib or GL: sampling clips between keyframes, crossfade blending, and the
/// skin matrices packed for the bone texture. Poses are in model space (raylib's glTF loader bakes the hierarchy).
/// </summary>
internal static class SkinningMath
{
    /// <summary>Texels (RGBA32F) per bone in the bone texture: the top three rows of the column-vector skin matrix.</summary>
    public const int RowsPerBone = 3;

    /// <summary>
    /// Where <paramref name="frame"/> falls in a clip of <paramref name="keyFrames"/> keyframes: the two keyframes around
    /// it and the weight of the second. Clamped to the clip.
    /// </summary>
    public static void Keyframes(float frame, int keyFrames, out int first, out int second, out float t)
    {
        if (keyFrames <= 1 || !(frame > 0))
        {
            first = second = 0;
            t = 0f;
            return;
        }
        var last = keyFrames - 1;
        if (frame >= last)
        {
            first = second = last;
            t = 0f;
            return;
        }
        first = (int)frame;
        second = first + 1;
        t = frame - first;
    }

    /// <summary>One bone between two poses: translation and scale lerped, rotation slerped (shortest arc).</summary>
    public static BonePose Lerp(in BonePose a, in BonePose b, float t)
    {
        if (t <= 0f) return a;
        if (t >= 1f) return b;
        return new BonePose(Vector3.Lerp(a.Translation, b.Translation, t), Quaternion.Slerp(a.Rotation, b.Rotation, t),
            Vector3.Lerp(a.Scale, b.Scale, t));
    }

    /// <summary>Every bone of <paramref name="output"/> between <paramref name="a"/> and <paramref name="b"/>.</summary>
    public static void Lerp(ReadOnlySpan<BonePose> a, ReadOnlySpan<BonePose> b, float t, Span<BonePose> output)
    {
        var n = Math.Min(output.Length, Math.Min(a.Length, b.Length));
        for (var i = 0; i < n; i++) output[i] = Lerp(a[i], b[i], t);
    }

    /// <summary>
    /// The crossfade: blends the outgoing clip's pose in <paramref name="pose"/> towards <paramref name="target"/> by
    /// <paramref name="blend"/> (0 keeps the outgoing pose, 1 is the target), in place.
    /// </summary>
    public static void Blend(Span<BonePose> pose, ReadOnlySpan<BonePose> target, float blend)
    {
        var n = Math.Min(pose.Length, target.Length);
        for (var i = 0; i < n; i++) pose[i] = Lerp(pose[i], target[i], blend);
    }

    /// <summary>
    /// The skin matrix of each bone, inverse bind pose then current pose (a vertex in the bind pose to where the bone has
    /// moved it), written as <see cref="RowsPerBone"/> vec4 rows per bone: row r holds column r of the System.Numerics
    /// matrix, i.e. row r of the column-vector matrix GLSL multiplies with.
    /// </summary>
    public static void SkinRows(ReadOnlySpan<BonePose> bind, ReadOnlySpan<BonePose> pose, Span<Vector4> rows)
    {
        var n = Math.Min(Math.Min(bind.Length, pose.Length), rows.Length / RowsPerBone);
        for (var i = 0; i < n; i++)
        {
            var bindMatrix = bind[i].ToMatrix();
            if (!Matrix4x4.Invert(bindMatrix, out var inverse)) inverse = Matrix4x4.Identity;
            WriteRows(inverse * pose[i].ToMatrix(), rows.Slice(i * RowsPerBone, RowsPerBone));
        }
    }

    /// <summary>Identity skin matrices (the bind pose) for every bone in <paramref name="rows"/>.</summary>
    public static void IdentityRows(Span<Vector4> rows)
    {
        for (var i = 0; i + RowsPerBone <= rows.Length; i += RowsPerBone)
        {
            rows[i] = Vector4.UnitX;
            rows[i + 1] = Vector4.UnitY;
            rows[i + 2] = Vector4.UnitZ;
        }
    }

    public static void WriteRows(in Matrix4x4 m, Span<Vector4> rows)
    {
        rows[0] = new Vector4(m.M11, m.M21, m.M31, m.M41);
        rows[1] = new Vector4(m.M12, m.M22, m.M32, m.M42);
        rows[2] = new Vector4(m.M13, m.M23, m.M33, m.M43);
    }

    /// <summary>What the vertex shader computes for one bone: <paramref name="position"/> through packed rows.</summary>
    public static Vector3 Apply(ReadOnlySpan<Vector4> rows, Vector3 position)
    {
        var p = new Vector4(position, 1f);
        return new Vector3(Vector4.Dot(rows[0], p), Vector4.Dot(rows[1], p), Vector4.Dot(rows[2], p));
    }
}

/// <summary>Picks CPU or GPU skinning for one animated entity (see <see cref="Animators.Skinning"/>).</summary>
internal static class SkinningPolicy
{
    /// <summary>The most bones GPU skinning takes: raylib stores bone indices as bytes.</summary>
    public const int MaxBones = 256;

    /// <summary>
    /// GPU when it was asked for, the skeleton fits <paramref name="maxBones"/>, and the model's surfaces have skinned
    /// shader variants (<paramref name="shadersReady"/>: the built-in shaders, or a surface shader whose own
    /// <c>.vert</c> calls <c>yetiDeform</c>, and no shader brought by the model file); otherwise CPU.
    /// </summary>
    public static SkinningMode Choose(SkinningMode requested, int bones, int maxBones, bool hasSkinnedMesh, bool shadersReady) =>
        requested == SkinningMode.Gpu && bones > 0 && bones <= Math.Min(maxBones, MaxBones) && hasSkinnedMesh && shadersReady
            ? SkinningMode.Gpu
            : SkinningMode.Cpu;

    /// <summary>
    /// Whether a surface shader's vertex shader can be compiled with skinning: its own <c>.vert</c> must include
    /// <c>yeti_vertex.glsl</c> and call the <c>yetiDeform</c> hook. Null (no own <c>.vert</c>: the built-in one) can.
    /// </summary>
    public static bool VertexShaderSkins(string? vertexSource) =>
        vertexSource == null || vertexSource.Contains("yetiDeform", StringComparison.Ordinal) && vertexSource.Contains("yeti_vertex.glsl", StringComparison.Ordinal);
}

/// <summary>
/// The layout and budget of the bone texture GPU skinning reads: one RGBA32F texture holding every animated entity's
/// skin matrices for the frame, <see cref="SkinningMath.RowsPerBone"/> texels per bone, <see cref="BonesPerRow"/> bones
/// per texel row. An entity's bones are contiguous from its offset.
/// </summary>
internal static class BoneTextureLayout
{
    public const int BonesPerRow = 256;
    public const int Width = BonesPerRow * SkinningMath.RowsPerBone; // 768 texels: within GL 3.3's guaranteed 1024
    public const int MinRows = 16;

    /// <summary>Rows the texture may grow to: GL 3.3 guarantees textures of 1024 x 1024.</summary>
    public const int MaxRows = 1024;

    /// <summary>The most bone matrices one frame holds: 262,144 (e.g. 4,096 characters of 64 bones).</summary>
    public const int Capacity = BonesPerRow * MaxRows;

    /// <summary>Bytes per bone: 3 texels of 4 floats.</summary>
    public const int BytesPerBone = SkinningMath.RowsPerBone * 16;

    /// <summary>The texel of bone <paramref name="index"/>'s first row (the shader computes the same).</summary>
    public static (int X, int Y) Texel(int index) => (index % BonesPerRow * SkinningMath.RowsPerBone, index / BonesPerRow);

    /// <summary>The texture rows <paramref name="bones"/> matrices need.</summary>
    public static int RowsUsed(int bones) => (bones + BonesPerRow - 1) / BonesPerRow;

    /// <summary>The allocated row count for <paramref name="bones"/>: a power of two from <see cref="MinRows"/>, at most <see cref="MaxRows"/>.</summary>
    public static int RowsFor(int bones)
    {
        var rows = MinRows;
        var needed = RowsUsed(bones);
        while (rows < needed && rows < MaxRows) rows *= 2;
        return rows;
    }
}

/// <summary>
/// Bookkeeping for the vertex buffers GPU skinning adds to a shared model's meshes (one per mesh: bone indices and
/// weights at attribute locations 6 and 7, interleaved): uploaded once per model, freed exactly once when the model unloads or hot reloads.
/// </summary>
internal sealed class BoneBuffers
{
    private readonly List<Yeti.Backend.GpuBuffer> _buffers = [];

    /// <summary>Per mesh of the model: whether it has bone attributes (meshes without them draw with the static shaders).</summary>
    public bool[] Skinned { get; private set; } = [];

    /// <summary>Whether the upload has run (successfully or not); it is tried once per model.</summary>
    public bool Uploaded { get; private set; }

    /// <summary>Whether any mesh got bone attributes.</summary>
    public bool Any { get; private set; }

    /// <summary>Whether a material of the model brought its own (non-default) shader, which has no skinned variant.</summary>
    public bool OwnShaders { get; set; }

    public int BufferCount => _buffers.Count;

    public void Begin(int meshCount)
    {
        Skinned = new bool[meshCount];
        Uploaded = true;
    }

    /// <summary>Records mesh <paramref name="mesh"/>'s new bone stream (indices and weights, interleaved: <see cref="Backend.MeshGpu.BoneStream"/>).</summary>
    public void Add(int mesh, Yeti.Backend.GpuBuffer bones)
    {
        _buffers.Add(bones);
        Skinned[mesh] = true;
        Any = true;
    }

    /// <summary>Deletes every buffer through <paramref name="delete"/> once, and forgets them. Returns how many.</summary>
    public int Release(Action<Yeti.Backend.GpuBuffer> delete)
    {
        var n = 0;
        foreach (var id in _buffers)
        {
            if (id.IsNull) continue;
            delete(id);
            n++;
        }
        _buffers.Clear();
        Skinned = [];
        Uploaded = Any = OwnShaders = false;
        return n;
    }
}

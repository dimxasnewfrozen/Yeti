using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Yeti.Backend;

/// <summary>A uniform's GLSL type (samplers are <see cref="TextureSlot"/>s, not members).</summary>
internal enum UniformType
{
    /// <summary><c>float</c>.</summary>
    Float,

    /// <summary><c>vec2</c>.</summary>
    Vec2,

    /// <summary><c>vec3</c>.</summary>
    Vec3,

    /// <summary><c>vec4</c>.</summary>
    Vec4,

    /// <summary><c>int</c> (and <c>bool</c>).</summary>
    Int,

    /// <summary><c>ivec2</c>.</summary>
    IVec2,

    /// <summary><c>ivec3</c>.</summary>
    IVec3,

    /// <summary><c>ivec4</c>.</summary>
    IVec4,

    /// <summary><c>mat3</c> (std140: three vec4 columns).</summary>
    Mat3,

    /// <summary><c>mat4</c>.</summary>
    Mat4,
}

/// <summary>A member of a program's uniform block.</summary>
/// <param name="Name">The GLSL name, without <c>[0]</c>.</param>
/// <param name="Type">Its type.</param>
/// <param name="ArrayLength">Elements; 1 for a plain uniform.</param>
/// <param name="Offset">Byte offset in the block (std140 rules).</param>
/// <param name="Stride">Bytes between array elements (std140: rounded up to 16).</param>
internal readonly record struct UniformMember(string Name, UniformType Type, int ArrayLength, int Offset, int Stride)
{
    /// <summary>The bytes it occupies.</summary>
    public int Size => ArrayLength == 1 ? UniformLayout.SizeOf(Type) : Stride * ArrayLength;
}

/// <summary>A sampler uniform and the logical texture unit it reads.</summary>
/// <param name="Name">The GLSL name (without <c>[0]</c> for an array).</param>
/// <param name="Unit">The logical unit (0..15); an array's elements read <paramref name="Unit"/>, +1, ...</param>
/// <param name="Count">Elements: 1 for a plain sampler.</param>
internal readonly record struct TextureSlot(string Name, int Unit, int Count = 1);

/// <summary>A storage buffer or image a shader reads or writes (M22, D-076).</summary>
/// <param name="Name">The GLSL name (the block's name for a buffer, the variable's for an image).</param>
/// <param name="Slot">The logical storage slot (<c>layout(binding = N)</c>), 0..<see cref="StorageSlots.Count"/>-1.</param>
/// <param name="Texture">An image (storage texture); otherwise a buffer.</param>
/// <param name="Writable">Written by the shader (compute only): the compute pass must declare it.</param>
internal readonly record struct StorageSlot(string Name, int Slot, bool Texture, bool Writable);

/// <summary>A vertex shader input.</summary>
/// <param name="Name">The GLSL name.</param>
/// <param name="Location">Its location (-1 when the backend couldn't tell).</param>
internal readonly record struct VertexInput(string Name, int Location);

/// <summary>std140 sizes and alignments.</summary>
internal static class UniformLayout
{
    /// <summary>The bytes one value of <paramref name="type"/> occupies.</summary>
    public static int SizeOf(UniformType type) => type switch
    {
        UniformType.Float or UniformType.Int => 4,
        UniformType.Vec2 or UniformType.IVec2 => 8,
        UniformType.Vec3 or UniformType.IVec3 => 12,
        UniformType.Vec4 or UniformType.IVec4 => 16,
        UniformType.Mat3 => 48,
        UniformType.Mat4 => 64,
        _ => 16,
    };

    /// <summary>The alignment of a plain (non-array) member.</summary>
    public static int AlignOf(UniformType type) => type switch
    {
        UniformType.Float or UniformType.Int => 4,
        UniformType.Vec2 or UniformType.IVec2 => 8,
        _ => 16,
    };

    /// <summary>Rounds <paramref name="value"/> up to a multiple of <paramref name="alignment"/>.</summary>
    public static int Align(int value, int alignment) => (value + alignment - 1) / alignment * alignment;
}

/// <summary>
/// What a program reads: its uniforms laid out as one block (addressed by member name, std140-like offsets in the
/// order they are given), the logical texture unit of each sampler, and its vertex inputs. Callers look members up
/// once with <see cref="Find"/> and keep the index, as they keep GL locations today.
/// </summary>
internal sealed class ShaderReflection
{
    private readonly Dictionary<string, int> _byName;

    private ShaderReflection(UniformMember[] members, int blockSize, TextureSlot[] textures, VertexInput[] inputs,
        StorageSlot[]? storage = null, (int X, int Y, int Z) workgroupSize = default)
    {
        Members = members;
        BlockSize = blockSize;
        Textures = textures;
        Inputs = inputs;
        Storage = storage ?? [];
        WorkgroupSize = workgroupSize;
        _byName = new Dictionary<string, int>(members.Length, StringComparer.Ordinal);
        for (var i = 0; i < members.Length; i++) _byName[members[i].Name] = i;
    }

    /// <summary>The block's members.</summary>
    public IReadOnlyList<UniformMember> Members { get; }

    /// <summary>The block's size in bytes (a multiple of 16).</summary>
    public int BlockSize { get; }

    /// <summary>The samplers and their units.</summary>
    public IReadOnlyList<TextureSlot> Textures { get; }

    /// <summary>The vertex inputs.</summary>
    public IReadOnlyList<VertexInput> Inputs { get; }

    /// <summary>The storage buffers and images it uses (M22), program-wide.</summary>
    public IReadOnlyList<StorageSlot> Storage { get; }

    /// <summary>A compute shader's workgroup size (<c>local_size_x/y/z</c>); (0, 0, 0) for graphics programs.</summary>
    public (int X, int Y, int Z) WorkgroupSize { get; }

    /// <summary>Whether this is a compute shader's reflection.</summary>
    public bool IsCompute => WorkgroupSize.X > 0;

    /// <summary>The index of the member called <paramref name="name"/>, or -1 (writes to -1 are ignored, like GL location -1).</summary>
    public int Find(string name) => _byName.TryGetValue(name, out var i) ? i : -1;

    /// <summary>The logical unit of the sampler called <paramref name="name"/>, or -1.</summary>
    public int FindTexture(string name)
    {
        foreach (var t in Textures)
            if (t.Name == name) return t.Unit;
        return -1;
    }

    /// <summary>The location of the vertex input called <paramref name="name"/>, or -1 (also when it isn't active).</summary>
    public int FindInput(string name)
    {
        foreach (var i in Inputs)
            if (i.Name == name) return i.Location;
        return -1;
    }

    /// <summary>A program with nothing to set: what a shader that failed to compile reflects (every lookup is -1).</summary>
    public static ShaderReflection Empty { get; } = Build([], [], []);

    /// <summary>
    /// Lays out a block: <paramref name="uniforms"/> get std140 offsets in the order given; <paramref name="samplers"/>
    /// (name, element count) get their unit from <see cref="TextureUnits"/>, or else the lowest units no other sampler
    /// of the program uses (an array takes consecutive ones).
    /// </summary>
    public static ShaderReflection Build(
        IEnumerable<(string Name, UniformType Type, int ArrayLength)> uniforms, IEnumerable<(string Name, int Count)> samplers,
        IEnumerable<VertexInput> inputs, IEnumerable<StorageSlot>? storage = null, (int X, int Y, int Z) workgroupSize = default)
    {
        var members = new List<UniformMember>();
        var offset = 0;
        foreach (var (name, type, length) in uniforms)
        {
            int stride, align;
            if (length > 1)
            {
                stride = UniformLayout.Align(UniformLayout.SizeOf(type), 16);
                align = 16;
            }
            else
            {
                stride = UniformLayout.SizeOf(type);
                align = UniformLayout.AlignOf(type);
            }
            offset = UniformLayout.Align(offset, align);
            var member = new UniformMember(name, type, Math.Max(1, length), offset, stride);
            members.Add(member);
            offset += member.Size;
        }

        return new ShaderReflection([.. members], UniformLayout.Align(offset, 16), AssignUnits(samplers), [.. inputs], CheckStorage(storage), workgroupSize);
    }

    /// <summary>
    /// A reflection whose block layout a compiler already decided (SDL3: SPIRV-Cross over the linked SPIR-V, D-074):
    /// <paramref name="members"/> keep their offsets and strides as given, and <paramref name="blockSize"/> is rounded up
    /// to 16. Samplers get their units as in <see cref="Build"/>.
    /// </summary>
    /// <exception cref="ArgumentException">A member with a negative offset, a stride smaller than its type, an array
    /// with no stride, two members with one name, or a member that ends past the block.</exception>
    /// <exception cref="ArgumentException">Also: a storage slot outside 0..<see cref="StorageSlots.Count"/>-1, or two
    /// storage resources of one kind on one slot.</exception>
    public static ShaderReflection FromLayout(
        IEnumerable<UniformMember> members, int blockSize, IEnumerable<(string Name, int Count)> samplers, IEnumerable<VertexInput> inputs,
        IEnumerable<StorageSlot>? storage = null, (int X, int Y, int Z) workgroupSize = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(blockSize);
        var list = members.ToArray();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in list)
        {
            if (!names.Add(m.Name)) throw new ArgumentException($"Uniform '{m.Name}' appears twice.", nameof(members));
            if (m.Offset < 0 || m.ArrayLength < 1) throw new ArgumentException($"Uniform '{m.Name}' has offset {m.Offset} and length {m.ArrayLength}.", nameof(members));
            if (m.ArrayLength > 1 && m.Stride < UniformLayout.SizeOf(m.Type))
                throw new ArgumentException($"Uniform '{m.Name}' has stride {m.Stride}, less than its {m.Type}.", nameof(members));
            if (m.Offset + m.Size > blockSize)
                throw new ArgumentException($"Uniform '{m.Name}' ends at byte {m.Offset + m.Size}, past the {blockSize}-byte block.", nameof(members));
        }
        return new ShaderReflection(list, UniformLayout.Align(blockSize, 16), AssignUnits(samplers), [.. inputs], CheckStorage(storage), workgroupSize);
    }

    /// <summary>The storage slots, checked: each in range, and no two resources of one kind on one slot.</summary>
    private static StorageSlot[] CheckStorage(IEnumerable<StorageSlot>? storage)
    {
        if (storage == null) return [];
        var list = storage.ToArray();
        for (var i = 0; i < list.Length; i++)
        {
            var s = list[i];
            if ((uint)s.Slot >= StorageSlots.Count)
                throw new ArgumentException($"Storage {(s.Texture ? "image" : "buffer")} '{s.Name}' is on slot {s.Slot}; the slots are 0..{StorageSlots.Count - 1} (layout(binding = N)).", nameof(storage));
            for (var j = 0; j < i; j++)
                if (list[j].Slot == s.Slot && list[j].Texture == s.Texture)
                    throw new ArgumentException($"Storage {(s.Texture ? "images" : "buffers")} '{list[j].Name}' and '{s.Name}' share slot {s.Slot}.", nameof(storage));
        }
        return list;
    }

    /// <summary>
    /// Gives each sampler (name, element count) its unit from <see cref="TextureUnits"/>, or else the lowest units no
    /// other sampler of the program uses (an array takes consecutive ones).
    /// </summary>
    private static TextureSlot[] AssignUnits(IEnumerable<(string Name, int Count)> samplers)
    {
        var list = samplers.ToList();
        var units = new int[list.Count];
        var used = new HashSet<int>();
        for (var i = 0; i < list.Count; i++)
        {
            units[i] = TextureUnits.Fixed(list[i].Name);
            if (units[i] < 0) continue;
            for (var e = 0; e < Math.Max(1, list[i].Count); e++) used.Add(units[i] + e);
        }
        for (var i = 0; i < list.Count; i++)
        {
            if (units[i] >= 0) continue;
            var count = Math.Max(1, list[i].Count);
            var next = 0;
            while (!Free(next, count)) next++;
            units[i] = next;
            for (var e = 0; e < count; e++) used.Add(next + e);
        }
        var textures = new TextureSlot[list.Count];
        for (var i = 0; i < list.Count; i++) textures[i] = new TextureSlot(list[i].Name, units[i], Math.Max(1, list[i].Count));
        return textures;

        bool Free(int first, int count)
        {
            for (var e = 0; e < count; e++)
                if (used.Contains(first + e)) return false;
            return true;
        }
    }
}

/// <summary>
/// The logical texture units with a fixed meaning (docs/design/backend-abstraction.md 3.1). The documented shader
/// contract (Components3D, <c>Lighting</c>): 0 the albedo (<c>texture0</c>), 1–4 the material textures (the built-in lit
/// shader's PBR maps on 1–5), 5–8 free for a custom renderable's own textures, 9–11 the motion data, last frame's bones and the reflections (TAA or SSR, M22 S4), 12 the image-based lighting atlas, 13 the
/// bone texture, 14 the directional shadow atlas, 15 the spot/point atlas.
/// The engine's own shaders bind their samplers at the units listed here. A sampler not in the table takes the lowest
/// unit no other sampler of its program uses. GL sets every sampler to its unit once, after linking; SDL3 (M20) remaps
/// the units to contiguous slots per stage. The numbers are the contract on every backend.
/// </summary>
internal static class TextureUnits
{
    /// <summary>The albedo texture (<c>texture0</c>; also the image of 2D and screen-shader draws).</summary>
    public const int Albedo = 0;

    /// <summary>The first unit for material textures (<c>MaterialUniforms</c>), up to <see cref="LastMaterial"/>.</summary>
    public const int FirstMaterial = 1;

    /// <summary>The last unit for material textures.</summary>
    public const int LastMaterial = 4;

    /// <summary>The first unit free for a custom renderable's own textures (the sky's images also use 5–10).</summary>
    public const int FirstFree = 5;

    /// <summary>The image-based lighting atlas (<c>yetiIbl</c>, M22): the sky's and the reflection probes' prefiltered light.</summary>
    public const int Ibl = 12;

    /// <summary>
    /// The motion vectors' data (<c>yetiMotionData</c>, vertex stage, M22 S4): last frame's view-projections and moved
    /// draws' model matrices. Only bound while a camera draws its motion vectors (SDL3), and never over a draw's own unit 9.
    /// </summary>
    public const int MotionData = 9;

    /// <summary>
    /// GPU skinning's previous bone texture (<c>yetiPrevBones</c>, vertex stage, M22 S4): last frame's bones, for motion
    /// vectors. Only bound while a camera draws its motion vectors (SDL3), and never over a draw's own unit 10.
    /// </summary>
    public const int PreviousBones = 10;

    /// <summary>
    /// The lit shader's screen-space reflections (<c>yetiSsr</c>, M22 S4): last frame's reflections. Only bound while a
    /// camera uses them (SDL3), and never over a draw's own unit 11.
    /// </summary>
    public const int Ssr = 11;

    /// <summary>GPU skinning's bone texture (<c>yetiBones</c>, vertex stage).</summary>
    public const int Bones = 13;

    /// <summary>The directional shadow atlas (<c>shadowMap</c>).</summary>
    public const int ShadowMap = 14;

    /// <summary>The spot and point shadow atlas (<c>localShadowMap</c>).</summary>
    public const int LocalShadowMap = 15;

    /// <summary>The number of logical units (GL 3.3 guarantees 16 per stage).</summary>
    public const int Count = 16;

    /// <summary>The terrain's units: height 0, splat weights 1–2, layer albedos 3–10, layer normal maps 7–10 (in place of albedos 4–7).</summary>
    public const int TerrainHeight = 0, TerrainSplat0 = 1, TerrainSplat1 = 2, TerrainAlbedo = 3, TerrainNormal = 7;

    /// <summary>The fixed unit of a sampler name (an array's first element), or -1.</summary>
    public static int Fixed(string name) => name switch
    {
        // raylib's material maps, as its DrawMesh binds them (texture1/2: the metalness and normal maps).
        "texture0" => Albedo,
        "texture1" => 1,
        "texture2" => 2,
        // The built-in lit shader's PBR maps (M22), on raylib's material map numbers.
        "yetiMetalnessMap" => 1,
        "yetiNormalMap" => 2,
        "yetiRoughnessMap" => 3,
        "yetiOcclusionMap" => 4,
        "yetiEmissionMap" => 5,
        // The engine-wide contract.
        "yetiIbl" => Ibl,
        "yetiBones" => Bones,
        "yetiPrevBones" => PreviousBones,
        "yetiMotionData" => MotionData,
        "yetiSsr" => Ssr,
        "shadowMap" => ShadowMap,
        "localShadowMap" => LocalShadowMap,
        // decal.frag
        "normalMap" => 1,
        "depthCopy" => 2,
        // sky.frag: the panorama, or the six cube faces (+X -X +Y -Y +Z -Z)
        "panorama" => FirstFree,
        "faces" => FirstFree,
        // terrain.vert/.frag
        "terrainHeight" => TerrainHeight,
        "terrainSplat0" => TerrainSplat0,
        "terrainSplat1" => TerrainSplat1,
        "layerAlbedo0" => TerrainAlbedo,
        "layerAlbedo1" => TerrainAlbedo + 1,
        "layerAlbedo2" => TerrainAlbedo + 2,
        "layerAlbedo3" => TerrainAlbedo + 3,
        "layerAlbedo4" => TerrainAlbedo + 4,
        "layerAlbedo5" => TerrainAlbedo + 5,
        "layerAlbedo6" => TerrainAlbedo + 6,
        "layerAlbedo7" => TerrainAlbedo + 7,
        "layerNormal0" => TerrainNormal,
        "layerNormal1" => TerrainNormal + 1,
        "layerNormal2" => TerrainNormal + 2,
        "layerNormal3" => TerrainNormal + 3,
        _ => -1,
    };
}

/// <summary>
/// The vertex input locations of raylib's default attribute names (its <c>glBindAttribLocation</c> table) and Yeti's
/// instance attributes. Shaders that declare these names read the same streams on every backend.
/// </summary>
internal static class AttributeLocations
{
    /// <summary>Position (vec3).</summary>
    public const int Position = 0;

    /// <summary>Texture coordinate (vec2).</summary>
    public const int TexCoord = 1;

    /// <summary>Normal (vec3).</summary>
    public const int Normal = 2;

    /// <summary>Colour (RGBA8, normalized).</summary>
    public const int Color = 3;

    /// <summary>Tangent (vec4).</summary>
    public const int Tangent = 4;

    /// <summary>Second texture coordinate (vec2).</summary>
    public const int TexCoord2 = 5;

    /// <summary>Bone indices (4 × u8).</summary>
    public const int BoneIndices = 6;

    /// <summary>Bone weights (vec4).</summary>
    public const int BoneWeights = 7;

    /// <summary>Instance model matrix (mat4: 10..13).</summary>
    public const int InstanceTransform = 10;

    /// <summary>Instance tint.</summary>
    public const int InstanceColor = 14;

    /// <summary>Instance bone offset.</summary>
    public const int InstanceBoneOffset = 15;

    /// <summary>The location of a known attribute name, or -1.</summary>
    public static int Of(string name) => name switch
    {
        "vertexPosition" => Position,
        "vertexTexCoord" => TexCoord,
        "vertexNormal" => Normal,
        "vertexColor" => Color,
        "vertexTangent" => Tangent,
        "vertexTexCoord2" => TexCoord2,
        "vertexBoneIds" or "vertexBoneIndices" => BoneIndices,
        "vertexBoneWeights" => BoneWeights,
        "instanceTransform" => InstanceTransform,
        "instanceColor" => InstanceColor,
        "instanceBoneOffset" => InstanceBoneOffset,
        _ => -1,
    };

    /// <summary>Every known name (for binding them before a GL link).</summary>
    public static IReadOnlyList<string> Names { get; } =
    [
        "vertexPosition", "vertexTexCoord", "vertexNormal", "vertexColor", "vertexTangent", "vertexTexCoord2",
        "vertexBoneIds", "vertexBoneIndices", "vertexBoneWeights", "instanceTransform", "instanceColor", "instanceBoneOffset",
    ];
}

/// <summary>
/// A filled uniform block for <see cref="ICommandList.PushUniforms"/>: the bytes laid out by the program's
/// <see cref="ShaderReflection"/>, and which members were set (only those are applied).
/// </summary>
internal readonly ref struct UniformBlock
{
    /// <summary>Wraps a block.</summary>
    public UniformBlock(GpuShader shader, ReadOnlySpan<byte> data, ulong dirty, bool dirtyHigh)
    {
        Shader = shader;
        Data = data;
        Dirty = dirty;
        DirtyHigh = dirtyHigh;
    }

    /// <summary>The program it belongs to.</summary>
    public GpuShader Shader { get; }

    /// <summary>The block bytes.</summary>
    public ReadOnlySpan<byte> Data { get; }

    /// <summary>Set members 0..63, one bit each.</summary>
    public ulong Dirty { get; }

    /// <summary>Whether any member at index 64 or above was set.</summary>
    public bool DirtyHigh { get; }

    /// <summary>Whether member <paramref name="index"/> was set.</summary>
    public bool IsSet(int index) => index < 64 ? (Dirty & (1UL << index)) != 0 : DirtyHigh;
}

/// <summary>
/// Writes uniforms by member index into a block (a <c>stackalloc</c>'d or pooled span of at least
/// <see cref="ShaderReflection.BlockSize"/> bytes), then <see cref="Done"/> makes the <see cref="UniformBlock"/> to
/// push. A member index of -1 (a name the program doesn't have) is ignored. Matrices are stored so the shader sees the
/// same <c>mat4</c> raylib's <c>SetShaderValueMatrix</c> gives it today: GLSL's <c>m[c][r]</c> is the
/// <see cref="Matrix4x4"/>'s <c>M(r+1)(c+1)</c>.
/// </summary>
internal ref struct UniformWriter
{
    private readonly GpuShader _shader;
    private readonly ShaderReflection _reflection;
    private readonly Span<byte> _data;
    private ulong _dirty;
    private bool _dirtyHigh;

    /// <summary>Starts a block for <paramref name="shader"/> over <paramref name="data"/>.</summary>
    /// <exception cref="ArgumentException"><paramref name="data"/> is shorter than the block.</exception>
    public UniformWriter(GpuShader shader, ShaderReflection reflection, Span<byte> data)
    {
        if (data.Length < reflection.BlockSize)
            throw new ArgumentException($"The uniform block needs {reflection.BlockSize} bytes; got {data.Length}.", nameof(data));
        _shader = shader;
        _reflection = reflection;
        _data = data;
    }

    /// <summary>Sets a <c>float</c>.</summary>
    public void Set(int member, float value)
    {
        if (At(member, UniformType.Float) is { } o) Write(o, value);
    }

    /// <summary>Sets an <c>int</c> or <c>bool</c>.</summary>
    public void Set(int member, int value)
    {
        if (At(member, UniformType.Int) is { } o) BinaryPrimitives.WriteInt32LittleEndian(_data[o..], value);
    }

    /// <summary>Sets a <c>vec2</c>.</summary>
    public void Set(int member, Vector2 value)
    {
        if (At(member, UniformType.Vec2) is { } o) MemoryMarshal.Write(_data[o..], in value);
    }

    /// <summary>Sets a <c>vec3</c>.</summary>
    public void Set(int member, in Vector3 value)
    {
        if (At(member, UniformType.Vec3) is { } o) MemoryMarshal.Write(_data[o..], in value);
    }

    /// <summary>Sets a <c>vec4</c>.</summary>
    public void Set(int member, in Vector4 value)
    {
        if (At(member, UniformType.Vec4) is { } o) MemoryMarshal.Write(_data[o..], in value);
    }

    /// <summary>Sets a <c>vec4</c> from a colour, normalized to 0..1 (as raylib's <c>colDiffuse</c>).</summary>
    public void Set(int member, Color value) =>
        Set(member, new Vector4(value.R / 255f, value.G / 255f, value.B / 255f, value.A / 255f));

    /// <summary>Sets an <c>ivec2</c>, <c>ivec3</c> or <c>ivec4</c> from the first 2, 3 or 4 values.</summary>
    public void Set(int member, int x, int y, int z = 0, int w = 0)
    {
        if (member < 0) return;
        var type = _reflection.Members[member].Type;
        if (type is not (UniformType.IVec2 or UniformType.IVec3 or UniformType.IVec4)) throw Mismatch(member, "ivec");
        var o = Mark(member);
        BinaryPrimitives.WriteInt32LittleEndian(_data[o..], x);
        BinaryPrimitives.WriteInt32LittleEndian(_data[(o + 4)..], y);
        if (type != UniformType.IVec2) BinaryPrimitives.WriteInt32LittleEndian(_data[(o + 8)..], z);
        if (type == UniformType.IVec4) BinaryPrimitives.WriteInt32LittleEndian(_data[(o + 12)..], w);
    }

    /// <summary>Sets a <c>mat4</c>, or a <c>mat3</c> from its upper-left 3×3.</summary>
    public void Set(int member, in Matrix4x4 value)
    {
        if (member < 0) return;
        var type = _reflection.Members[member].Type;
        if (type is not (UniformType.Mat4 or UniformType.Mat3)) throw Mismatch(member, "mat4");
        WriteMatrix(Mark(member), type, value);
    }

    // Arrays: values past the program's length are ignored, as glUniform*v ignores them (a driver may report a
    // shorter active array than declared when the last elements are never read).

    /// <summary>Sets the first elements of a <c>float[]</c>.</summary>
    public void SetArray(int member, scoped ReadOnlySpan<float> values)
    {
        if (ArrayAt(member, UniformType.Float, values.Length) is not { } m) return;
        var o = Mark(member);
        for (var i = 0; i < Math.Min(values.Length, m.ArrayLength); i++) Write(o + i * m.Stride, values[i]);
    }

    /// <summary>Sets the first elements of an <c>int[]</c>.</summary>
    public void SetArray(int member, scoped ReadOnlySpan<int> values)
    {
        if (ArrayAt(member, UniformType.Int, values.Length) is not { } m) return;
        var o = Mark(member);
        for (var i = 0; i < Math.Min(values.Length, m.ArrayLength); i++) BinaryPrimitives.WriteInt32LittleEndian(_data[(o + i * m.Stride)..], values[i]);
    }

    /// <summary>Sets the first elements of a <c>vec2[]</c>.</summary>
    public void SetArray(int member, scoped ReadOnlySpan<Vector2> values)
    {
        if (ArrayAt(member, UniformType.Vec2, values.Length) is not { } m) return;
        var o = Mark(member);
        for (var i = 0; i < Math.Min(values.Length, m.ArrayLength); i++) MemoryMarshal.Write(_data[(o + i * m.Stride)..], in values[i]);
    }

    /// <summary>Sets the first elements of a <c>vec3[]</c>.</summary>
    public void SetArray(int member, scoped ReadOnlySpan<Vector3> values)
    {
        if (ArrayAt(member, UniformType.Vec3, values.Length) is not { } m) return;
        var o = Mark(member);
        for (var i = 0; i < Math.Min(values.Length, m.ArrayLength); i++) MemoryMarshal.Write(_data[(o + i * m.Stride)..], in values[i]);
    }

    /// <summary>Sets the first elements of a <c>vec4[]</c>.</summary>
    public void SetArray(int member, scoped ReadOnlySpan<Vector4> values)
    {
        if (ArrayAt(member, UniformType.Vec4, values.Length) is not { } m) return;
        var o = Mark(member);
        for (var i = 0; i < Math.Min(values.Length, m.ArrayLength); i++) MemoryMarshal.Write(_data[(o + i * m.Stride)..], in values[i]);
    }

    /// <summary>Sets the first elements of a <c>mat4[]</c>.</summary>
    public void SetArray(int member, scoped ReadOnlySpan<Matrix4x4> values)
    {
        if (ArrayAt(member, UniformType.Mat4, values.Length) is not { } m) return;
        var o = Mark(member);
        for (var i = 0; i < Math.Min(values.Length, m.ArrayLength); i++) WriteMatrix(o + i * m.Stride, UniformType.Mat4, values[i]);
    }

    /// <summary>The block to push.</summary>
    public readonly UniformBlock Done() => new(_shader, _data[.._reflection.BlockSize], _dirty, _dirtyHigh);

    /// <summary>
    /// Marks members as set without writing them: values already in the block (written earlier, when nothing could be
    /// pushed) go out with this push.
    /// </summary>
    public void Include(ulong dirty, bool dirtyHigh)
    {
        _dirty |= dirty;
        _dirtyHigh |= dirtyHigh;
    }

    private int? At(int member, UniformType type)
    {
        if (member < 0) return null;
        var m = _reflection.Members[member];
        if (m.Type != type) throw Mismatch(member, type.ToString());
        return Mark(member);
    }

    private UniformMember? ArrayAt(int member, UniformType type, int count)
    {
        if (member < 0 || count == 0) return null; // nothing to set: the member stays as it was
        var m = _reflection.Members[member];
        if (m.Type != type) throw Mismatch(member, type + "[]");
        return m;
    }

    private int Mark(int member)
    {
        if (member < 64) _dirty |= 1UL << member;
        else _dirtyHigh = true;
        return _reflection.Members[member].Offset;
    }

    private readonly void Write(int offset, float value) => BinaryPrimitives.WriteSingleLittleEndian(_data[offset..], value);

    private readonly void WriteMatrix(int o, UniformType type, in Matrix4x4 m)
    {
        // Column c of the GLSL matrix is (M1c, M2c, M3c, M4c): raylib's MatrixToFloatV order.
        if (type == UniformType.Mat4)
        {
            var t = Matrix4x4.Transpose(m);
            MemoryMarshal.Write(_data[o..], in t);
            return;
        }
        // mat3 in std140: three vec4 columns, the fourth component padding.
        Write(o, m.M11); Write(o + 4, m.M21); Write(o + 8, m.M31);
        Write(o + 16, m.M12); Write(o + 20, m.M22); Write(o + 24, m.M32);
        Write(o + 32, m.M13); Write(o + 36, m.M23); Write(o + 40, m.M33);
    }

    private readonly ArgumentException Mismatch(int member, string wanted) =>
        new($"Uniform '{_reflection.Members[member].Name}' is {_reflection.Members[member].Type}, not {wanted}.");
}

/// <summary>
/// Reads uniform, sampler and input declarations straight from GLSL source, for devices that don't compile it (the
/// <see cref="RecordingDevice"/>). Declaration order gives the layout; array sizes may be integer literals or
/// <c>#define</c>d constants. Preprocessor conditionals are ignored (every declaration counts).
/// </summary>
internal static partial class GlslDeclarations
{
    [GeneratedRegex(@"^\s*uniform\s+(?:(?:lowp|mediump|highp)\s+)?(\w+)\s+(\w+)\s*(?:\[\s*(\w+)\s*\])?\s*;", RegexOptions.Multiline)]
    private static partial Regex UniformRegex();

    [GeneratedRegex(@"^\s*(?:layout\s*\(\s*location\s*=\s*(\d+)\s*\)\s*)?in\s+(?:(?:lowp|mediump|highp)\s+)?\w+\s+(\w+)\s*;", RegexOptions.Multiline)]
    private static partial Regex InputRegex();

    [GeneratedRegex(@"^\s*#\s*define\s+(\w+)\s+(\d+)\s*$", RegexOptions.Multiline)]
    private static partial Regex DefineRegex();

    // Storage (M22): layout(std430, binding = N) [qualifiers] buffer Name, and layout(rgba8, binding = N) [qualifiers]
    // uniform [qualifiers] image2D name.
    [GeneratedRegex(@"layout\s*\(([^)]*)\)\s*((?:\w+\s+)*?)buffer\s+(\w+)")]
    private static partial Regex StorageBufferRegex();

    [GeneratedRegex(@"layout\s*\(([^)]*)\)\s*((?:\w+\s+)*?)uniform\s+((?:\w+\s+)*?)[iu]?image\w*\s+(\w+)")]
    private static partial Regex StorageImageRegex();

    [GeneratedRegex(@"\bbinding\s*=\s*(\d+)")]
    private static partial Regex BindingRegex();

    [GeneratedRegex(@"layout\s*\(([^)]*local_size_[xyz][^)]*)\)\s*in\s*;")]
    private static partial Regex WorkgroupRegex();

    [GeneratedRegex(@"local_size_([xyz])\s*=\s*(\d+)")]
    private static partial Regex LocalSizeRegex();

    /// <summary>The reflection of a vertex + fragment pair, as a GL driver would report it (names shared by both stages once).</summary>
    public static ShaderReflection Reflect(string vertex, string fragment)
    {
        var defines = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var source in (ReadOnlySpan<string>)[vertex, fragment])
            foreach (Match d in DefineRegex().Matches(source))
                defines[d.Groups[1].Value] = int.Parse(d.Groups[2].Value, CultureInfo.InvariantCulture);

        var uniforms = new List<(string, UniformType, int)>();
        var samplers = new List<(string, int)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var source in (ReadOnlySpan<string>)[vertex, fragment])
            foreach (Match u in UniformRegex().Matches(source))
            {
                var (typeName, name) = (u.Groups[1].Value, u.Groups[2].Value);
                if (!seen.Add(name)) continue;
                var length = 1;
                if (u.Groups[3].Success)
                {
                    var size = u.Groups[3].Value;
                    length = int.TryParse(size, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : defines.GetValueOrDefault(size, 1);
                }
                if (typeName.Contains("sampler", StringComparison.Ordinal))
                {
                    samplers.Add((name, length));
                    continue;
                }
                if (TypeOf(typeName) is not { } type) continue;
                uniforms.Add((name, type, length));
            }

        var inputs = new List<VertexInput>();
        foreach (Match i in InputRegex().Matches(vertex))
        {
            var name = i.Groups[2].Value;
            var location = i.Groups[1].Success ? int.Parse(i.Groups[1].Value, CultureInfo.InvariantCulture) : AttributeLocations.Of(name);
            inputs.Add(new VertexInput(name, location));
        }
        var storage = new List<StorageSlot>();
        foreach (var source in (ReadOnlySpan<string>)[vertex, fragment]) Storage(source, storage);
        return ShaderReflection.Build(uniforms, samplers, inputs, storage);
    }

    /// <summary>
    /// The reflection of a compute shader (M22): its loose uniforms and samplers as for a program, its storage buffers and
    /// images (slot from <c>binding</c>, writable unless <c>readonly</c>) and its workgroup size (1 for an axis not given).
    /// </summary>
    public static ShaderReflection ReflectCompute(string source)
    {
        var program = Reflect("", source);
        var size = (X: 1, Y: 1, Z: 1);
        if (WorkgroupRegex().Match(source) is { Success: true } w)
            foreach (Match axis in LocalSizeRegex().Matches(w.Groups[1].Value))
            {
                var n = int.Parse(axis.Groups[2].Value, CultureInfo.InvariantCulture);
                switch (axis.Groups[1].Value)
                {
                    case "x": size.X = n; break;
                    case "y": size.Y = n; break;
                    default: size.Z = n; break;
                }
            }
        var storage = new List<StorageSlot>();
        Storage(source, storage, compute: true);
        var uniforms = new List<(string, UniformType, int)>();
        foreach (var m in program.Members) uniforms.Add((m.Name, m.Type, m.ArrayLength));
        var samplers = new List<(string, int)>();
        foreach (var t in program.Textures) samplers.Add((t.Name, t.Count));
        return ShaderReflection.Build(uniforms, samplers, [], storage, size);
    }

    /// <summary>Adds the storage buffers and images <paramref name="source"/> declares (each name once).</summary>
    private static void Storage(string source, List<StorageSlot> into, bool compute = false)
    {
        foreach (Match b in StorageBufferRegex().Matches(source))
            Add(b.Groups[3].Value, b.Groups[1].Value, b.Groups[2].Value, texture: false);
        foreach (Match i in StorageImageRegex().Matches(source))
            Add(i.Groups[4].Value, i.Groups[1].Value, i.Groups[2].Value + " " + i.Groups[3].Value, texture: true);

        void Add(string name, string layout, string qualifiers, bool texture)
        {
            foreach (var s in into)
                if (s.Name == name && s.Texture == texture) return;
            var binding = BindingRegex().Match(layout);
            var slot = binding.Success ? int.Parse(binding.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
            var writable = compute && Array.IndexOf(qualifiers.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries), "readonly") < 0;
            into.Add(new StorageSlot(name, slot, texture, writable));
        }
    }

    /// <summary>The uniform type of a GLSL type name, or null for samplers, structs and unsupported types.</summary>
    public static UniformType? TypeOf(string glslType) => glslType switch
    {
        "float" => UniformType.Float,
        "vec2" => UniformType.Vec2,
        "vec3" => UniformType.Vec3,
        "vec4" => UniformType.Vec4,
        "int" or "bool" => UniformType.Int,
        "ivec2" => UniformType.IVec2,
        "ivec3" => UniformType.IVec3,
        "ivec4" => UniformType.IVec4,
        "mat3" => UniformType.Mat3,
        "mat4" => UniformType.Mat4,
        _ => null,
    };
}

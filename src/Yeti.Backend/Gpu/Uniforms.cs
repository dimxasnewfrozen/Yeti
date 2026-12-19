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
/// <param name="Name">The GLSL name.</param>
/// <param name="Unit">The logical unit (0..15).</param>
internal readonly record struct TextureSlot(string Name, int Unit);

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

    private ShaderReflection(UniformMember[] members, int blockSize, TextureSlot[] textures, VertexInput[] inputs)
    {
        Members = members;
        BlockSize = blockSize;
        Textures = textures;
        Inputs = inputs;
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

    /// <summary>The index of the member called <paramref name="name"/>, or -1 (writes to -1 are ignored, like GL location -1).</summary>
    public int Find(string name) => _byName.TryGetValue(name, out var i) ? i : -1;

    /// <summary>The logical unit of the sampler called <paramref name="name"/>, or -1.</summary>
    public int FindTexture(string name)
    {
        foreach (var t in Textures)
            if (t.Name == name) return t.Unit;
        return -1;
    }

    /// <summary>
    /// Lays out a block: <paramref name="uniforms"/> get std140 offsets in the order given; <paramref name="samplers"/>
    /// get their unit from <see cref="TextureUnits"/>, or else the lowest unit no other sampler of the program uses.
    /// </summary>
    public static ShaderReflection Build(
        IEnumerable<(string Name, UniformType Type, int ArrayLength)> uniforms, IEnumerable<string> samplers, IEnumerable<VertexInput> inputs)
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

        var names = samplers.ToList();
        var units = new int[names.Count];
        var used = new HashSet<int>();
        for (var i = 0; i < names.Count; i++)
        {
            units[i] = TextureUnits.Fixed(names[i]);
            if (units[i] >= 0) used.Add(units[i]);
        }
        var next = 0;
        for (var i = 0; i < names.Count; i++)
        {
            if (units[i] >= 0) continue;
            while (used.Contains(next)) next++;
            units[i] = next;
            used.Add(next);
        }
        var textures = new TextureSlot[names.Count];
        for (var i = 0; i < names.Count; i++) textures[i] = new TextureSlot(names[i], units[i]);
        return new ShaderReflection([.. members], UniformLayout.Align(offset, 16), textures, [.. inputs]);
    }
}

/// <summary>
/// The logical texture units with a fixed meaning: the documented shader contract (Components3D: 0 albedo, 1–4 the
/// material textures, 13 bones, 14 the directional shadow atlas, 15 the spot/point atlas). Other samplers take the
/// lowest free unit. S5 completes the table with the engine shaders' names.
/// </summary>
internal static class TextureUnits
{
    /// <summary>The fixed unit of a sampler name, or -1.</summary>
    public static int Fixed(string name) => name switch
    {
        "texture0" => 0,
        "texture1" => 1,
        "texture2" => 2,
        "yetiBones" => 13,
        "shadowMap" => 14,
        "localShadowMap" => 15,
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

    /// <summary>Sets the first elements of a <c>float[]</c>.</summary>
    public void SetArray(int member, scoped ReadOnlySpan<float> values)
    {
        if (ArrayAt(member, UniformType.Float, values.Length) is not { } m) return;
        var o = Mark(member);
        for (var i = 0; i < values.Length; i++) Write(o + i * m.Stride, values[i]);
    }

    /// <summary>Sets the first elements of an <c>int[]</c>.</summary>
    public void SetArray(int member, scoped ReadOnlySpan<int> values)
    {
        if (ArrayAt(member, UniformType.Int, values.Length) is not { } m) return;
        var o = Mark(member);
        for (var i = 0; i < values.Length; i++) BinaryPrimitives.WriteInt32LittleEndian(_data[(o + i * m.Stride)..], values[i]);
    }

    /// <summary>Sets the first elements of a <c>vec2[]</c>.</summary>
    public void SetArray(int member, scoped ReadOnlySpan<Vector2> values)
    {
        if (ArrayAt(member, UniformType.Vec2, values.Length) is not { } m) return;
        var o = Mark(member);
        for (var i = 0; i < values.Length; i++) MemoryMarshal.Write(_data[(o + i * m.Stride)..], in values[i]);
    }

    /// <summary>Sets the first elements of a <c>vec3[]</c>.</summary>
    public void SetArray(int member, scoped ReadOnlySpan<Vector3> values)
    {
        if (ArrayAt(member, UniformType.Vec3, values.Length) is not { } m) return;
        var o = Mark(member);
        for (var i = 0; i < values.Length; i++) MemoryMarshal.Write(_data[(o + i * m.Stride)..], in values[i]);
    }

    /// <summary>Sets the first elements of a <c>vec4[]</c>.</summary>
    public void SetArray(int member, scoped ReadOnlySpan<Vector4> values)
    {
        if (ArrayAt(member, UniformType.Vec4, values.Length) is not { } m) return;
        var o = Mark(member);
        for (var i = 0; i < values.Length; i++) MemoryMarshal.Write(_data[(o + i * m.Stride)..], in values[i]);
    }

    /// <summary>Sets the first elements of a <c>mat4[]</c>.</summary>
    public void SetArray(int member, scoped ReadOnlySpan<Matrix4x4> values)
    {
        if (ArrayAt(member, UniformType.Mat4, values.Length) is not { } m) return;
        var o = Mark(member);
        for (var i = 0; i < values.Length; i++) WriteMatrix(o + i * m.Stride, UniformType.Mat4, values[i]);
    }

    /// <summary>The block to push.</summary>
    public readonly UniformBlock Done() => new(_shader, _data[.._reflection.BlockSize], _dirty, _dirtyHigh);

    private int? At(int member, UniformType type)
    {
        if (member < 0) return null;
        var m = _reflection.Members[member];
        if (m.Type != type) throw Mismatch(member, type.ToString());
        return Mark(member);
    }

    private UniformMember? ArrayAt(int member, UniformType type, int count)
    {
        if (member < 0) return null;
        var m = _reflection.Members[member];
        if (m.Type != type) throw Mismatch(member, type + "[]");
        if (count > m.ArrayLength)
            throw new ArgumentException($"Uniform '{m.Name}' has {m.ArrayLength} elements; {count} were given.");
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

    /// <summary>The reflection of a vertex + fragment pair, as a GL driver would report it (names shared by both stages once).</summary>
    public static ShaderReflection Reflect(string vertex, string fragment)
    {
        var defines = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var source in (ReadOnlySpan<string>)[vertex, fragment])
            foreach (Match d in DefineRegex().Matches(source))
                defines[d.Groups[1].Value] = int.Parse(d.Groups[2].Value, CultureInfo.InvariantCulture);

        var uniforms = new List<(string, UniformType, int)>();
        var samplers = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var source in (ReadOnlySpan<string>)[vertex, fragment])
            foreach (Match u in UniformRegex().Matches(source))
            {
                var (typeName, name) = (u.Groups[1].Value, u.Groups[2].Value);
                if (!seen.Add(name)) continue;
                if (typeName.Contains("sampler", StringComparison.Ordinal))
                {
                    samplers.Add(name);
                    continue;
                }
                if (TypeOf(typeName) is not { } type) continue;
                var length = 1;
                if (u.Groups[3].Success)
                {
                    var size = u.Groups[3].Value;
                    length = int.TryParse(size, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : defines.GetValueOrDefault(size, 1);
                }
                uniforms.Add((name, type, length));
            }

        var inputs = new List<VertexInput>();
        foreach (Match i in InputRegex().Matches(vertex))
        {
            var name = i.Groups[2].Value;
            var location = i.Groups[1].Success ? int.Parse(i.Groups[1].Value, CultureInfo.InvariantCulture) : AttributeLocations.Of(name);
            inputs.Add(new VertexInput(name, location));
        }
        return ShaderReflection.Build(uniforms, samplers, inputs);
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

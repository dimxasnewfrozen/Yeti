using System.Globalization;
using System.Text;
using Yeti.Backend;

namespace Yeti.Graphics;

/// <summary>One member of a v2 record (<see cref="Std430Layout"/>): a GLSL name, its type and its array length (1: not an array).</summary>
/// <param name="Name">The GLSL name, also the name of the v1 uniform it carries (when it has one).</param>
/// <param name="Type">Its type (<see cref="UniformType.Float"/>, <see cref="UniformType.Int"/>, vectors, <see cref="UniformType.Mat4"/>).</param>
/// <param name="Count">The array length (1: a plain member).</param>
/// <param name="CountMacro">The GLSL macro the declaration's length names (a light limit such as <c>MAX_POINT</c>), or null for the number.</param>
internal readonly record struct RecordMember(string Name, UniformType Type, int Count = 1, string? CountMacro = null);

/// <summary>
/// A GLSL struct or uniform block laid out with std430's rules, or std140's (M23 A6c): the offsets and the size the C#
/// writers use, and the declaration, generated from the same member list so the two never disagree. Scalars align to 4,
/// <c>vec2</c> to 8, <c>vec3</c>, <c>vec4</c> and <c>mat4</c> to 16; an array's stride is its element's size rounded up to
/// its alignment under std430 (so <c>vec3[]</c> has 16, <c>float[]</c> 4) and to 16 under std140 (<c>float[]</c> 16 too);
/// the size is rounded up to 16. Under std430 a struct aligns only to its largest member's alignment, so the stride of an
/// array of it (<c>records[]</c>) would be shorter than that size when no member aligns to 16 (a family of scalars and
/// <c>vec2</c>s): the declaration then ends with explicit padding words, so the GLSL stride is <see cref="Size"/> too
/// (record arenas need a multiple of 16). Pure.
/// </summary>
internal sealed class Std430Layout
{
    private readonly Dictionary<string, int> _byName = new(StringComparer.Ordinal);

    /// <summary>Lays out <paramref name="members"/> as the struct (or block) <paramref name="name"/>; <paramref name="std140"/>: a uniform block's rules.</summary>
    public Std430Layout(string name, IReadOnlyList<RecordMember> members, bool std140 = false)
    {
        Name = name;
        Std140 = std140;
        Members = members;
        Offsets = new int[members.Count];
        Strides = new int[members.Count];
        var offset = 0;
        var structAlign = 1;
        for (var i = 0; i < members.Count; i++)
        {
            var m = members[i];
            var (size, align) = SizeAlign(m.Type);
            var array = IsArray(m);
            if (array && std140) align = 16;
            structAlign = Math.Max(structAlign, align);
            var stride = array ? Align(size, align) : size;
            offset = Align(offset, align);
            Offsets[i] = offset;
            Strides[i] = stride;
            offset += array ? stride * m.Count : size;
            _byName.Add(m.Name, i);
        }
        Size = Align(offset, 16);
        Alignment = std140 ? 16 : structAlign;
        // std430's own stride would be Align(offset, Alignment): pad the declaration up to Size when that is shorter.
        PaddingWords = std140 || Align(offset, Alignment) == Size ? 0 : (Size - offset) / 4;
    }

    /// <summary>The GLSL name of the padding array (<see cref="PaddingWords"/>).</summary>
    public const string PaddingName = "yetiPad";

    /// <summary>The struct's alignment: its largest member's under std430 (16 under std140).</summary>
    public int Alignment { get; }

    /// <summary>
    /// The <c>uint</c> words the declaration adds at the end (<see cref="PaddingName"/>) so a std430 array of the struct
    /// has the stride <see cref="Size"/>: 0 when a member aligns to 16 or the members already fill a multiple of 16 bytes.
    /// </summary>
    public int PaddingWords { get; }

    /// <summary>The struct's GLSL name.</summary>
    public string Name { get; }

    /// <summary>Whether it is laid out with std140's rules (a uniform block).</summary>
    public bool Std140 { get; }

    /// <summary>The members, in order.</summary>
    public IReadOnlyList<RecordMember> Members { get; }

    /// <summary>Each member's byte offset.</summary>
    public int[] Offsets { get; }

    /// <summary>Each member's array stride (its size when it isn't an array).</summary>
    public int[] Strides { get; }

    /// <summary>The struct's size: the stride of an array of it.</summary>
    public int Size { get; }

    /// <summary>The offset of the member called <paramref name="name"/>.</summary>
    /// <exception cref="KeyNotFoundException">No such member.</exception>
    public int OffsetOf(string name) => Offsets[_byName[name]];

    /// <summary>The index of the member called <paramref name="name"/>, or -1.</summary>
    public int IndexOf(string name) => _byName.TryGetValue(name, out var i) ? i : -1;

    /// <summary>Whether <paramref name="member"/> is declared as an array (a length above 1, or one a macro names, which may be 1).</summary>
    public static bool IsArray(in RecordMember member) => member.Count > 1 || member.CountMacro != null;

    /// <summary>The size and alignment of one element of <paramref name="type"/> under std430.</summary>
    public static (int Size, int Align) SizeAlign(UniformType type) => type switch
    {
        UniformType.Float or UniformType.Int => (4, 4),
        UniformType.Vec2 or UniformType.IVec2 => (8, 8),
        UniformType.Vec3 or UniformType.IVec3 => (12, 16),
        UniformType.Vec4 or UniformType.IVec4 => (16, 16),
        UniformType.Mat3 => (48, 16), // three vec3 columns, each aligned to 16 (M23b B5c: user shaders)
        UniformType.Mat4 => (64, 16),
        _ => throw new NotSupportedException($"No std430 record member of type {type}."),
    };

    private static int Align(int value, int align) => (value + align - 1) / align * align;

    /// <summary>The GLSL type name of <paramref name="type"/>.</summary>
    public static string Glsl(UniformType type) => type switch
    {
        UniformType.Float => "float",
        UniformType.Int => "int",
        UniformType.Vec2 => "vec2",
        UniformType.Vec3 => "vec3",
        UniformType.Vec4 => "vec4",
        UniformType.IVec2 => "ivec2",
        UniformType.IVec3 => "ivec3",
        UniformType.IVec4 => "ivec4",
        UniformType.Mat3 => "mat3",
        UniformType.Mat4 => "mat4",
        _ => throw new NotSupportedException($"No GLSL record member of type {type}."),
    };

    /// <summary>The struct's GLSL declaration (std430 by its use in a buffer block).</summary>
    public string Declaration() => Declare("struct " + Name, "};\n");

    /// <summary>The uniform block's GLSL declaration at <paramref name="set"/> and <paramref name="binding"/>, as <paramref name="instance"/>.</summary>
    /// <remarks><paramref name="rename"/> gives members other GLSL names (M23b B5c: names a user shader's record macros take); the offsets don't change.</remarks>
    public string BlockDeclaration(int set, int binding, string instance, Func<string, string>? rename = null) => Declare(
        "layout(set = " + set.ToString(CultureInfo.InvariantCulture) + ", binding = " + binding.ToString(CultureInfo.InvariantCulture) + ", std140) uniform " + Name,
        "} " + instance + ";\n", rename);

    private string Declare(string head, string tail, Func<string, string>? rename = null)
    {
        var b = new StringBuilder();
        b.Append(head).Append("\n{\n");
        foreach (var m in Members)
        {
            b.Append("    ").Append(Glsl(m.Type)).Append(' ').Append(rename == null ? m.Name : rename(m.Name));
            if (IsArray(m))
                b.Append('[').Append(m.CountMacro ?? m.Count.ToString(CultureInfo.InvariantCulture)).Append(']');
            b.Append(";\n");
        }
        if (PaddingWords > 0) b.Append("    uint ").Append(PaddingName).Append('[').Append(PaddingWords.ToString(CultureInfo.InvariantCulture)).Append("];\n");
        b.Append(tail);
        return b.ToString();
    }
}

/// <summary>
/// Copies the values of a v1 uniform block into a v2 record, member by member and by name (M23 A6c): the engine keeps
/// writing its v1 programs' blocks as before (<see cref="LitShader"/>'s per-view upload, a surface's per-draw values), and
/// a v2 draw carries the same values in its records, so both paths light a surface from the same numbers. Members the v1
/// program doesn't have stay zero, as an unset uniform is. The copy plan is made once per program; copying allocates
/// nothing.
/// </summary>
internal sealed class BlockTranscoder
{
    private readonly (int Src, int Dst, int Bytes, int Count, int SrcStride, int DstStride)[] _plan;

    /// <summary>The plan for <paramref name="members"/> (indices into <paramref name="layout"/>) from <paramref name="reflection"/>'s block.</summary>
    public BlockTranscoder(Std430Layout layout, ShaderReflection reflection, ReadOnlySpan<int> members)
    {
        var plan = new List<(int, int, int, int, int, int)>(members.Length);
        foreach (var i in members)
        {
            var m = layout.Members[i];
            var v1 = reflection.Find(m.Name);
            if (v1 < 0) continue;
            var u = reflection.Members[v1];
            if (u.Type != m.Type) continue; // a mismatched declaration counts as none, as a mismatched glUniform did nothing
            var bytes = Std430Layout.SizeAlign(m.Type).Size;
            var count = Math.Min(m.Count, Math.Max(1, u.ArrayLength));
            plan.Add((u.Offset, layout.Offsets[i], bytes, count, u.ArrayLength > 1 ? u.Stride : bytes, layout.Strides[i]));
        }
        _plan = [.. plan];
    }

    /// <summary>The members copied (tests).</summary>
    public int Count => _plan.Length;

    /// <summary>Copies the planned members from <paramref name="block"/> (the v1 program's block) into <paramref name="record"/>.</summary>
    public void Copy(ReadOnlySpan<byte> block, Span<byte> record)
    {
        foreach (var (src, dst, bytes, count, srcStride, dstStride) in _plan)
        {
            if (count == 1)
            {
                block.Slice(src, bytes).CopyTo(record.Slice(dst, bytes));
                continue;
            }
            for (var k = 0; k < count; k++) block.Slice(src + k * srcStride, bytes).CopyTo(record.Slice(dst + k * dstStride, bytes));
        }
    }
}

/// <summary>What a v2 twin program draws (<see cref="V2Twin"/>).</summary>
internal enum V2ProgramKind
{
    /// <summary>The built-in lit shader (lit.vert, lit.frag): reads the draw's and the view's records.</summary>
    Lit,

    /// <summary>A built-in shadow depth shader (shadow.vert with shadow.frag or shadow_cutout.frag): reads the draw's record.</summary>
    Depth,

    /// <summary>An engine program that reads only its draw record (M23 A6d: the sky, its capture, the IBL filter).</summary>
    Plain,
}

/// <summary>
/// The v2 program an engine program draws with on the full tier (M23 A6c, D-077): the same GLSL compiled against shader
/// interface v2 (<see cref="LitInterface2"/>), with the transcoders that carry the v1 program's per-view and per-draw
/// uniform values into its view constants and draw records, and its view constants cached until the view changes.
/// </summary>
internal sealed class V2Twin
{
    /// <summary>
    /// Makes the twin of <paramref name="program"/> (its v1 reflection plans the copies), compiled with the light limits
    /// in <paramref name="defines"/> (<c>Lighting.FreezeDefines</c>), which size the view constants' arrays, reading the
    /// draw records of <paramref name="draw"/> (default: <see cref="LitInterface2.Mesh"/>; M23 A6d: the terrain's).
    /// </summary>
    public V2Twin(GpuShader shader, V2ProgramKind kind, bool skinned, GpuProgram program, string defines, V2DrawInterface? draw = null)
    {
        Shader = shader;
        Kind = kind;
        Skinned = skinned;
        DrawInterface = draw ?? LitInterface2.Mesh;
        if (kind == V2ProgramKind.Lit)
        {
            ViewLayout = LitInterface2.ViewLayout(defines);
            View = new BlockTranscoder(ViewLayout, program.Reflection, LitInterface2.AllMembers(ViewLayout));
        }
        Draw = new BlockTranscoder(DrawInterface.Layout, program.Reflection, DrawInterface.FromBlock);
        if (DrawInterface.Samplers is { } samplers)
            SamplerUnits = [.. samplers.Select(program.Reflection.FindTexture)];
        NormalMatrix = kind == V2ProgramKind.Lit || program.Reflection.Find("matNormal") >= 0;
    }

    /// <summary>
    /// Whether its draws compute the normal matrix: lit twins, and (M23b B5b) any twin whose v1 program reads
    /// <c>matNormal</c> (the impostor bake), as the v1 path computes it for such programs.
    /// </summary>
    public bool NormalMatrix { get; }

    /// <summary>
    /// A batch twin's v1 unit of each sampler slot (<see cref="V2DrawInterface.Samplers"/>), from the v1 program's own
    /// reflection (-1: the program doesn't read it); null for a mesh twin.
    /// </summary>
    public int[]? SamplerUnits { get; }

    /// <summary>The draw records the twin reads (their layout, the members copied from the v1 block, their GLSL).</summary>
    public V2DrawInterface DrawInterface { get; }

    /// <summary>The view constants' layout at the program's light limits (lit programs, std140), or null.</summary>
    public Std430Layout? ViewLayout { get; }

    /// <summary>The v2 program (<see cref="IGpuDevice2.CreateShader2"/>).</summary>
    public GpuShader Shader { get; }

    /// <summary>What it draws.</summary>
    public V2ProgramKind Kind { get; }

    /// <summary>Whether it is a skinned variant.</summary>
    public bool Skinned { get; }

    /// <summary>The view constants' copy from the v1 block (lit programs), or null.</summary>
    public BlockTranscoder? View { get; }

    /// <summary>The draw record's per-surface values from the v1 block.</summary>
    public BlockTranscoder Draw { get; }

    /// <summary>The view constants copied from the v1 block (lit programs): <see cref="ViewLayout"/>'s bytes.</summary>
    public byte[] ViewBytes = [];

    /// <summary>The v1 program's <see cref="GpuProgram.ViewVersion"/> <see cref="ViewBytes"/> hold; -1: not copied yet.</summary>
    public int ViewVersion = -1;

    /// <summary>The camera's ray-traced shadows stamp <see cref="ViewBytes"/> hold (M23b B2; 0: none).</summary>
    public int RtStamp;

    /// <summary>
    /// The twin's mesh-shader variant (M23 A7, <see cref="MeshletRendering"/>): the same fragment stage after the meshlet
    /// task and mesh stages, reading the same draw records; null where the device has no mesh shaders, meshlets are off, or
    /// for skinned and non-mesh twins.
    /// </summary>
    public GpuShader? Meshlet;

    /// <summary>
    /// How a lit twin compiles (M23b B2): its vertex and fragment files, its defines and include resolver, and its name;
    /// what <see cref="RayTraced"/> compiles again with <see cref="LitInterface2.RayTracedDefines"/>. Null for other twins.
    /// </summary>
    public (string Vertex, string Fragment, string Defines, Func<string, string?> Include, string Name)? Source;

    /// <summary>A ray-traced variant's bit: ray-traced shadows (M23b B2).</summary>
    public const int ShadowsVariant = 1;

    /// <summary>A ray-traced variant's bit: the probe volume's diffuse light (M23b B3a).</summary>
    public const int GlobalIlluminationVariant = 2;

    // Per variant (1..3: the bits above) and per meshlet or not: the shader, and 0 not compiled yet, 1 compiled, -1 failed.
    private readonly GpuShader[] _rayTraced = new GpuShader[8];
    private readonly int[] _rayTracedState = new int[8];

    /// <summary>
    /// The twin's ray-traced variant (M23b B2: <paramref name="variant"/> <see cref="ShadowsVariant"/>; B3a:
    /// <see cref="GlobalIlluminationVariant"/>, or both; <paramref name="meshlet"/>: of its <see cref="Meshlet"/> variant),
    /// compiled on first use on <paramref name="device"/> (a device with ray queries for shadows); null for twins without
    /// a <see cref="Source"/>, or when it fails (logged once through <paramref name="log"/>: the twin keeps its shadow maps
    /// and its image-based ambient).
    /// </summary>
    public GpuShader? RayTraced(IGpuDevice2 device, bool meshlet, Microsoft.Extensions.Logging.ILogger? log, int variant = ShadowsVariant)
    {
        if (Source is not { } s || (meshlet && Meshlet == null) || variant is < 1 or > 3) return null;
        var i = variant * 2 + (meshlet ? 1 : 0);
        if (_rayTracedState[i] == 1) return _rayTraced[i];
        if (_rayTracedState[i] < 0) return null;
        var defines = s.Defines + LitInterface2.RayTracedDefines(variant);
        var what = LitInterface2.RayTracedName(variant);
        var desc = meshlet
            ? new ShaderDesc2("", LitShader.ReadResourceRaw(s.Fragment), s.Name + " (meshlets, " + what + ")", defines, s.Include,
                MeshSource: LitShader.ReadResourceRaw("meshlet.mesh"), TaskSource: LitShader.ReadResourceRaw("meshlet.task"))
            : new ShaderDesc2(LitShader.ReadResourceRaw(s.Vertex), LitShader.ReadResourceRaw(s.Fragment), s.Name + " (" + what + ")", defines, s.Include);
        var result = device.CreateShader2(desc);
        if (!result.Ok)
        {
            _rayTracedState[i] = -1;
            if (log != null)
                Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(log,
                    "The {Variant} variant of the {Name} shader failed to compile; it keeps its shadow maps and ambient. {Log}", what, s.Name, result.Log);
            return null;
        }
        _rayTracedState[i] = 1;
        _rayTraced[i] = result.Shader;
        return result.Shader;
    }

    /// <summary>Destroys the ray-traced variants (with the twin).</summary>
    public void DestroyRayTraced(IGpuDevice device)
    {
        for (var i = 0; i < _rayTraced.Length; i++)
        {
            if (_rayTracedState[i] == 1) device.Destroy(_rayTraced[i]);
            _rayTraced[i] = default;
            _rayTracedState[i] = 0;
        }
    }
}

/// <summary>
/// The draw record of a family of v2 engine programs (M23 A6c/A6d): its std430 layout, the members a draw copies from the
/// v1 program's block (<see cref="BlockTranscoder"/>), and the generated <c>yeti_v2_draw.glsl</c> its programs include
/// (the struct, the accessor over push words 0–1 and a macro per v1 name). Every family's layout starts with
/// <see cref="LitInterface2.DrawLayout"/>'s members at the same offsets, so the engine's includes (yeti_vertex.glsl,
/// yeti_lighting.glsl) and <see cref="MeshDraw"/>'s record writer serve them all; a family appends its own members. A
/// batch family (<see cref="BatchInterface2"/>: the screen passes and 2D programs <see cref="Batch2D"/> draws) has no mesh
/// prefix and its own <c>yeti_platform.glsl</c>.
/// </summary>
internal sealed class V2DrawInterface
{
    private readonly string _extra;
    private readonly string[] _skip;
    private readonly string? _platform;
    private string? _glsl;

    /// <summary>
    /// A family with <paramref name="layout"/>, copying <paramref name="fromBlock"/> (member names) from the v1 block; with
    /// <paramref name="platform"/>, a batch family (no mesh prefix) whose programs include that <c>yeti_platform.glsl</c>.
    /// </summary>
    /// <exception cref="ArgumentException">A mesh family's <paramref name="layout"/> doesn't start with the mesh record's members at their offsets.</exception>
    public V2DrawInterface(string name, Std430Layout layout, IReadOnlyList<string> fromBlock, string extraGlsl, string[] skip, string? platform = null,
        string[]? samplers = null)
    {
        var mesh = LitInterface2.DrawLayout;
        for (var i = 0; platform == null && mesh != null && i < mesh.Members.Count; i++)
            if (i >= layout.Members.Count || layout.Members[i] != mesh.Members[i] || layout.Offsets[i] != mesh.Offsets[i])
                throw new ArgumentException($"The {name} draw record must start with the mesh record's members.", nameof(layout));
        Name = name;
        Layout = layout;
        FromBlock = [.. fromBlock.Select(layout.IndexOf)];
        _extra = extraGlsl;
        _skip = skip;
        _platform = platform;
        Samplers = samplers;
    }

    /// <summary>
    /// A batch family's samplers by slot (declaration order): slot <c>k</c> of the record's texture arrays holds the texture
    /// the v1 program reads <c>Samplers[k]</c> from. Null for a mesh family, whose arrays are indexed by v1 unit.
    /// </summary>
    public string[]? Samplers { get; }

    /// <summary>Whether its records start with the mesh record (<see cref="MeshDraw"/> writes them); false for a batch family.</summary>
    public bool MeshPrefix => _platform == null;

    /// <summary>A label (logs, tests).</summary>
    public string Name { get; }

    /// <summary>The record's layout.</summary>
    public Std430Layout Layout { get; }

    /// <summary>The members (indices into <see cref="Layout"/>) a draw copies from the v1 program's block.</summary>
    public int[] FromBlock { get; }

    /// <summary>The generated <c>yeti_v2_draw.glsl</c> of this family.</summary>
    public string Glsl => _glsl ??= LitInterface2.RecordGlsl(Layout, "YETI_V2_DRAW_GLSL", "yetiDraw", LitInterface2.DrawAddressWord, _extra, _skip);

    /// <summary>
    /// The include resolver of this family's programs: its own <c>yeti_v2_draw.glsl</c> (and a batch family's
    /// <c>yeti_platform.glsl</c>), the rest as <see cref="LitInterface2.Include"/>.
    /// </summary>
    public string? Include(string name) => name == LitInterface2.DrawInclude ? Glsl
        : name == ShaderPreprocessor.PlatformInclude && _platform != null ? _platform
        : LitInterface2.Include(name);
}

/// <summary>
/// Shader interface v2 for the engine's mesh programs (M23 A6c, D-077 A6 answer 2; docs/design/native-vulkan.md D4, D8):
/// the lit and shadow shaders compiled for the full tier read their per-draw values from a draw record, a std430 struct in
/// the frame ring (<see cref="RecordArena"/>) that the vertex and fragment stages read as a uniform block at set 2 with a
/// dynamic offset (M23b B0a: the uniform path, where storage loads cost the fragment stage; the meshlet stages follow its
/// address in push words 0–1), and their per-view lighting from the view constants, set 1's uniform block (std140, in the
/// frame ring with a dynamic offset: design D4's frame and view constants). Textures come through the heap's combined
/// image-sampler slots, the light clusters and the fog through its buffers and images, by indices in the draw record. The GLSL sources are the v1 ones: their uniform declarations sit under <c>#ifndef YETI_V2</c>, and the
/// includes generated here (<c>yeti_v2_draw.glsl</c>, <c>yeti_v2_lit.glsl</c>, and a v2 <c>yeti_platform.glsl</c>)
/// define each old name as a macro over the records. Custom user shaders (GLSL 330) keep the v1 path.
/// </summary>
/// <remarks>
/// <para><b>Conventions:</b> v2 programs keep the v1 renderer's matrices (raylib's order and arithmetic, the flipped
/// camera projection of the native backend) and draw in the frame recorder's v1-convention passes through an upright
/// viewport, so they land on the same pixels as their v1 twins. Their depth is the finite-far reverse-Z mapping v1 draws
/// had (stored = 1 − standard, D-077 A6b decision 1), bit for bit: <c>yetiClipPosition</c> applies v1's 0..1
/// fix-up and the pass's inverted depth range stores it reversed, because depth-derived effects (AO, fog) amplify any
/// rounding difference at 24-bit depth.</para>
/// <para><b>Atlases</b> keep v1's layout (D-077 A6b decision 2): the shadow writer draws with the light's projection as
/// v1 does, so <c>yetiNdcToUv</c> stays as it is for every reader.</para>
/// </remarks>
internal static class LitInterface2
{
    /// <summary>
    /// The push-constant words of a v2 draw or dispatch: the draw record's address (words 0 and 1, low and high; M23b B0a),
    /// which the stages that don't read it as a uniform (task, mesh, compute) follow.
    /// </summary>
    public const int DrawAddressWord = 0;

    /// <summary>The bytes of push constants that name a record by its address (words 0–1): kernels, which read records through it.</summary>
    public const int PushBytes = 8;

    /// <summary>The generated include with the draw record.</summary>
    public const string DrawInclude = "yeti_v2_draw.glsl";

    /// <summary>The generated include with the view constants.</summary>
    public const string LitInclude = "yeti_v2_lit.glsl";

    /// <summary>The v1 texture units a draw record names, in its <c>yetiTextures</c> array of combined heap slots (unit = index).</summary>
    public const int Units = TextureUnits.Count;

    /// <summary>The heap buffers a draw record names: the clusters' lights, cells and indices, then the fog's header.</summary>
    public const int ClusterLightsBuffer = 0, ClusterCellsBuffer = 1, ClusterIndicesBuffer = 2, FogHeaderBuffer = 3, Buffers = 4;

    /// <summary>The draw record (<c>YetiDrawRecord</c>): matrices, colour and surface values, the motion slot, heap indices.</summary>
    public static readonly Std430Layout DrawLayout = new("YetiDrawRecord",
    [
        new("mvp", UniformType.Mat4),
        new("matModel", UniformType.Mat4),
        new("matNormal", UniformType.Mat4),
        new("matView", UniformType.Mat4),
        new("matProjection", UniformType.Mat4),
        new("colDiffuse", UniformType.Vec4),
        new("yetiPbr", UniformType.Vec4),
        new("yetiEmission", UniformType.Vec4),
        new("yetiFragCoordFlip", UniformType.Vec4), // xy: yetiFragCoord's y scale and offset (the window counts rows from its bottom); z: the dither's phase (TemporalMath.DitherPhase)
        new("yetiMotion", UniformType.IVec4),
        new("emissive", UniformType.Float),
        new("unlit", UniformType.Int),
        new("alphaCutoff", UniformType.Float),
        new("occluderFade", UniformType.Float),
        new("receiveShadows", UniformType.Int),
        new("yetiPbrMaps", UniformType.Int),
        new("lodFade", UniformType.Int),
        new("instancing", UniformType.Int),
        new("yetiBoneOffset", UniformType.Int),
        new("yetiFogImage", UniformType.Int),
        new("yetiCoverage", UniformType.Int), // M24 A1: the camera's coverage mode for cut-out surfaces (MeshDraw.CoverageMode)
        new("yetiTranslucency", UniformType.Vec4), // M24 A1: the material's translucency (PbrSurface.Translucency)
        new("yetiWind", UniformType.Vec4), // M24 A3: the world wind (WindMath.Frame; yeti_wind.glsl)
        new("yetiWindGust", UniformType.Vec4),
        new("yetiWindWave", UniformType.Vec4),
        new("yetiWindResponse", UniformType.Vec4), // M24 A3: the draw's response (WindMath.Pack); zero: no wind
        new("yetiTextures", UniformType.Int, Units),
        new("yetiBuffers", UniformType.Int, Buffers),
    ]);

    /// <summary>The names of the draw record's members copied from the v1 block: the surface's values (the rest the draw computes).</summary>
    internal static readonly string[] SurfaceFromBlock =
        ["yetiPbr", "yetiEmission", "emissive", "unlit", "alphaCutoff", "occluderFade", "receiveShadows", "yetiPbrMaps", "lodFade", "yetiBoneOffset",
            "yetiTranslucency"];

    /// <summary>The draw record's members copied from the v1 block: the surface's values (the rest the draw computes).</summary>
    public static readonly int[] DrawFromBlock = [.. SurfaceFromBlock.Select(DrawLayout.IndexOf)];

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Std430Layout> ViewLayouts = new(StringComparer.Ordinal); // shader toolchain tests fill it in parallel

    /// <summary>
    /// The view constants (<c>YetiLitViewBlock</c>, set 1's uniform block, std140: yeti_lighting.glsl's per-view uniforms in
    /// their declared types) at the light limits <paramref name="defines"/> sets (<c>#define MAX_POINT 8</c> and the like; a limit it doesn't set takes
    /// yeti_lighting.glsl's default). Cached per defines.
    /// </summary>
    public static Std430Layout ViewLayout(string defines)
    {
        if (ViewLayouts.TryGetValue(defines, out var layout)) return layout;
        var limits = Limits(defines);
        var members = new List<RecordMember>(ViewMembers.Length);
        foreach (var m in ViewMembers)
            members.Add(m.CountMacro is { } macro ? m with { Count = limits.TryGetValue(macro, out var n) ? n : m.Count } : m);
        layout = new Std430Layout("YetiLitViewBlock", members, std140: true);
        ViewLayouts[defines] = layout;
        return layout;
    }

    /// <summary>The <c>#define NAME number</c> lines of <paramref name="defines"/>.</summary>
    public static Dictionary<string, int> Limits(string defines)
    {
        var limits = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var line in defines.Split('\n'))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 3 && parts[0] == "#define" && int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)) limits[parts[1]] = n;
        }
        return limits;
    }

    /// <summary>
    /// The engine's includes as a full-tier v2 mesh program resolves them: the generated <see cref="DrawInclude"/> and
    /// <see cref="LitInclude"/>, the v2 <c>yeti_platform.glsl</c> (<see cref="Platform"/>), and the engine's embedded
    /// includes as written (their v2 branches), with the light clusters and the fog (the native device has storage buffers
    /// and 3D storage images); null for other names.
    /// </summary>
    public static string? Include(string name) => name switch
    {
        DrawInclude => DrawGlsl,
        LitInclude => LitGlsl,
        ShaderPreprocessor.PlatformInclude => Platform,
        "yeti_vertex.glsl" or "yeti_lighting.glsl" or "yeti_brdf.glsl" or ClusteredLights.IncludeFile or FroxelFog.IncludeFile or MeshletInclude
            or RayTracedFrame.IncludeFile or RayTracedFrame.GiIncludeFile or FroxelFog.CommonFile or GpuParticles.IncludeFile
            or GpuProgram.WindIncludeFile => LitShader.ReadResourceRaw(name),
        _ => null,
    };

    private static string? _litGlsl;

    /// <summary>The draw record's include: the struct, its heap alias, <c>yetiDraw</c>, and a macro per v1 name it carries.</summary>
    public static string DrawGlsl => Mesh.Glsl;

    /// <summary>The members of the mesh record the generated include doesn't define a macro for (the heap's indices and the row flip).</summary>
    internal static readonly string[] DrawSkip = ["yetiTextures", "yetiBuffers", "yetiFogImage", "yetiFragCoordFlip"];

    /// <summary>The mesh programs' draw record (lit.vert/frag, the shadow shaders): <see cref="DrawLayout"/>.</summary>
    public static readonly V2DrawInterface Mesh = new("mesh", DrawLayout, SurfaceFromBlock, DrawTextures, DrawSkip);

    /// <summary>
    /// The push-constant words of a terrain chunk draw (M23 A6d): the chunk's first sample (x, z) as floats, after the
    /// draw record's words. One record per terrain instance and pass; each chunk pushes its corner.
    /// </summary>
    public const int TerrainChunkWord = 2;

    /// <summary>The bytes of push constants a terrain chunk draw sets (words 0–3).</summary>
    public const int TerrainPushBytes = 16;

    /// <summary>
    /// The terrain's draw record (M23 A6d; terrain.vert/frag and the terrain depth program): the mesh record, then the
    /// terrain's per-instance values (as <c>TerrainKind</c> writes them into the v1 block).
    /// </summary>
    public static readonly Std430Layout TerrainDrawLayout = new("YetiDrawRecord",
    [
        .. DrawLayout.Members,
        new("terrainOrigin", UniformType.Vec3),
        new("terrainBlend", UniformType.Float),
        new("terrainBaseColor", UniformType.Vec3),
        new("layerCount", UniformType.Int),
        new("terrainCell", UniformType.Vec2),
        new("terrainSamples", UniformType.Vec2),
        new("terrainSplatScale", UniformType.Vec2),
        new("terrainSplatSize", UniformType.Vec2),
        new("useNormals", UniformType.Int),
        new("layerTint", UniformType.Vec4, 8),
        new("layerParams", UniformType.Vec4, 8),
    ]);

    // The terrain's samplers by their v1 units (TextureUnits.Terrain*): heights 0, splat 1–2; its chunk corner from push
    // words 2–3. The layer textures are passed to functions, which Vulkan GLSL can't do with a sampler built from the heap,
    // so their names are the unit numbers (albedos 3–10, normals 7–10) and terrain.frag's v2 branch builds the sampler.
    private const string TerrainTextures = DrawTextures + """
        #define terrainChunk vec2(yetiPushF32(2), yetiPushF32(3))
        #define terrainHeight yetiDrawTexture(0)
        #define terrainSplat0 yetiDrawTexture(1)
        #define terrainSplat1 yetiDrawTexture(2)
        #define layerAlbedo0 3
        #define layerAlbedo1 4
        #define layerAlbedo2 5
        #define layerAlbedo3 6
        #define layerAlbedo4 7
        #define layerAlbedo5 8
        #define layerAlbedo6 9
        #define layerAlbedo7 10
        #define layerNormal0 7
        #define layerNormal1 8
        #define layerNormal2 9
        #define layerNormal3 10

        """;

    /// <summary>
    /// The sky's draw record (M23 A6d; sky.frag in a camera and as the IBL capture): the mesh record (so yeti_fog.glsl's
    /// v2 branch finds the camera's fog), then sky.frag's uniforms as <c>SkyRenderer</c> writes them into the v1 block.
    /// </summary>
    public static readonly Std430Layout SkyDrawLayout = new("YetiDrawRecord",
    [
        .. DrawLayout.Members,
        new("invViewProj", UniformType.Mat4),
        new("zenith", UniformType.Vec3),
        new("mode", UniformType.Int),
        new("horizon", UniformType.Vec3),
        new("horizonCurve", UniformType.Float),
        new("ground", UniformType.Vec3),
        new("sunCos", UniformType.Float),
        new("sunDir", UniformType.Vec3),
        new("sunGlow", UniformType.Float),
        new("sunColor", UniformType.Vec3),
        new("rotation", UniformType.Float),
        new("tint", UniformType.Vec3),
        new("fog", UniformType.Vec4),
    ]);

    // The sky's images by their v1 units (SkyRenderer.FirstUnit): the panorama on 5, the cube faces on 5..10 (sky.frag's
    // v2 branch reads faces[i] as yetiSkyFace(i)).
    private const string SkyTextures = DrawTextures + """
        #define panorama yetiDrawTexture(5)
        #define yetiSkyFace(i) yetiDrawTexture(5 + (i))

        """;

    /// <summary>The sky programs' draw record (M23 A6d): <see cref="SkyDrawLayout"/>.</summary>
    public static readonly V2DrawInterface Sky = new("sky", SkyDrawLayout,
        [.. SurfaceFromBlock, "invViewProj", "zenith", "mode", "horizon", "horizonCurve", "ground", "sunCos", "sunDir", "sunGlow", "sunColor", "rotation", "tint",
            "fog"],
        SkyTextures, DrawSkip);

    /// <summary>The image-based lighting filter's draw record (M23 A6d; ibl_filter.frag): the mesh record, then its tile's uniforms.</summary>
    public static readonly Std430Layout IblDrawLayout = new("YetiDrawRecord",
    [
        .. DrawLayout.Members,
        new("mode", UniformType.Int),
        new("roughness", UniformType.Float),
        new("sourceSize", UniformType.Float),
        new("samples", UniformType.Int),
    ]);

    /// <summary>The image-based lighting filter's draw record (M23 A6d): <see cref="IblDrawLayout"/>; its source on unit 0 (<c>texture0</c>).</summary>
    public static readonly V2DrawInterface Ibl = new("ibl", IblDrawLayout, [.. SurfaceFromBlock, "mode", "roughness", "sourceSize", "samples"], DrawTextures,
        DrawSkip);

    /// <summary>
    /// The foliage programs' draw record (M23b B5a; foliage.vert with lit.frag, shadow.frag and shadow_cutout.frag): the
    /// mesh record, then the wind and the interactors as <c>FoliagePrograms.SetWind</c> writes them into the v1 block.
    /// </summary>
    public static readonly Std430Layout FoliageDrawLayout = new("YetiDrawRecord",
    [
        .. DrawLayout.Members,
        new("foliageWind", UniformType.Vec4),
        new("foliageWave", UniformType.Vec4),
        new("foliageBend", UniformType.Vec4),
        new("foliageWindStep", UniformType.Float),
        new("foliageInteractorCount", UniformType.Int),
        new("foliageInteractors", UniformType.Vec4, 32),
        new("foliageInteractorStrength", UniformType.Vec4, 8),
        new("foliageBlade", UniformType.Vec4), // M24 A1: blade width, fewest pixels, pixel scale, root occlusion
    ]);

    /// <summary>
    /// The foliage programs' draw record (M23b B5a): <see cref="FoliageDrawLayout"/>. Its include also defines
    /// <c>YETI_FOLIAGE</c> (M24 A1), so lit.frag reads the plant's occlusion from foliage.vert and shades it as foliage.
    /// </summary>
    public static readonly V2DrawInterface Foliage = new("foliage", FoliageDrawLayout,
        [.. SurfaceFromBlock, "foliageWind", "foliageWave", "foliageBend", "foliageWindStep", "foliageInteractorCount", "foliageInteractors",
            "foliageInteractorStrength", "foliageBlade"],
        DrawTextures + FoliageDefine, DrawSkip);

    /// <summary>The line the foliage family's include adds (M24 A1): lit.frag shades the foliage programs as foliage.</summary>
    internal const string FoliageDefine = "#define YETI_FOLIAGE 1\n";

    /// <summary>
    /// The decals' draw record (M23b B5b; decal.vert/frag): the mesh record, then the decal's box and the camera's
    /// reconstruction values as <c>DecalRenderer</c> writes them into the v1 block. Its normal map on unit 1, the depth copy
    /// on unit 2.
    /// </summary>
    public static readonly Std430Layout DecalDrawLayout = new("YetiDrawRecord",
    [
        .. DrawLayout.Members,
        new("decalInverse", UniformType.Mat4),
        new("invViewProj", UniformType.Mat4),
        new("viewportPx", UniformType.Vec4),
        new("decalX", UniformType.Vec3),
        new("hasNormalMap", UniformType.Int),
        new("decalY", UniformType.Vec3),
        new("angleFade", UniformType.Vec2),
        new("depthTexel", UniformType.Vec2),
    ]);

    private const string DecalTextures = DrawTextures + """
        #define normalMap yetiDrawTexture(1)
        #define depthCopy yetiDrawTexture(2)

        """;

    /// <summary>The decals' draw record (M23b B5b): <see cref="DecalDrawLayout"/>.</summary>
    public static readonly V2DrawInterface Decal = new("decal", DecalDrawLayout,
        [.. SurfaceFromBlock, "decalInverse", "invViewProj", "viewportPx", "decalX", "hasNormalMap", "decalY", "angleFade", "depthTexel"], DecalTextures, DrawSkip);

    /// <summary>
    /// The impostors' draw record (M23b B5b; impostor.vert with impostor.frag and impostor_depth.frag): the mesh record,
    /// then the atlas's values as <c>ImpostorRenderer</c> writes them into the v1 block. The normal atlas on unit 1.
    /// </summary>
    public static readonly Std430Layout ImpostorDrawLayout = new("YetiDrawRecord",
    [
        .. DrawLayout.Members,
        new("impostorCenter", UniformType.Vec3),
        new("impostorRadius", UniformType.Float),
        new("impostorGrid", UniformType.Vec4),
        new("impostorViews", UniformType.Int),
    ]);

    private const string ImpostorTextures = DrawTextures + """
        #define texture1 yetiDrawTexture(1)

        """;

    /// <summary>The impostors' draw record (M23b B5b): <see cref="ImpostorDrawLayout"/>.</summary>
    public static readonly V2DrawInterface Impostor = new("impostor", ImpostorDrawLayout,
        [.. SurfaceFromBlock, "impostorCenter", "impostorRadius", "impostorGrid", "impostorViews"], ImpostorTextures, DrawSkip);

    /// <summary>The impostor bake's draw record (M23b B5b; impostor_bake.vert/frag): the mesh record and which atlas the pass bakes.</summary>
    public static readonly Std430Layout ImpostorBakeDrawLayout = new("YetiDrawRecord", [.. DrawLayout.Members, new("bakeNormals", UniformType.Int)]);

    /// <summary>The impostor bake's draw record (M23b B5b): <see cref="ImpostorBakeDrawLayout"/>.</summary>
    public static readonly V2DrawInterface ImpostorBake = new("impostor bake", ImpostorBakeDrawLayout, [.. SurfaceFromBlock, "bakeNormals"], DrawTextures, DrawSkip);

    /// <summary>The terrain programs' draw record (M23 A6d): <see cref="TerrainDrawLayout"/>.</summary>
    public static readonly V2DrawInterface Terrain = new("terrain", TerrainDrawLayout,
        [.. SurfaceFromBlock, "terrainOrigin", "terrainBlend", "terrainBaseColor", "layerCount", "terrainCell", "terrainSamples", "terrainSplatScale",
            "terrainSplatSize", "useNormals", "layerTint", "layerParams"],
        TerrainTextures, DrawSkip);

    internal const string DrawTextures = """
        // The draw's textures, by the v1 unit each name read (TextureUnits): combined heap slots, each with the sampler a v1
        // unit gave it (M23b B0a: one descriptor fetch per sample).
        #define yetiDrawTexture(unit) yetiHeapCombined[yetiDraw.yetiTextures[unit]]
        #define texture0 yetiDrawTexture(0)
        #define yetiMetalnessMap yetiDrawTexture(1)
        #define yetiNormalMap yetiDrawTexture(2)
        #define yetiRoughnessMap yetiDrawTexture(3)
        #define yetiOcclusionMap yetiDrawTexture(4)
        #define yetiEmissionMap yetiDrawTexture(5)
        #define yetiMotionData yetiDrawTexture(9)
        #define yetiPrevBones yetiDrawTexture(10)
        #define yetiSsr yetiDrawTexture(11)
        #define yetiIbl yetiDrawTexture(12)
        #define yetiBones yetiDrawTexture(13)
        #define shadowMap yetiDrawTexture(14)
        #define localShadowMap yetiDrawTexture(15)

        """;

    /// <summary>
    /// The view constants' include: set 1's uniform block (std140, arrays sized by the light-limit macros) declared as
    /// <c>yetiLitView</c> in place of the prelude's frame block, and a macro per v1 name it carries.
    /// </summary>
    public static string LitGlsl => _litGlsl ??= ViewGlsl();

    /// <summary>
    /// <see cref="LitGlsl"/> without the macros of <paramref name="skip"/> (M23b B5c: a user shader's twin, whose own
    /// declarations of those names read its draw record, as its v1 program reads its own block).
    /// </summary>
    public static string LitGlslWithout(IReadOnlyCollection<string> skip) => skip.Count == 0 ? LitGlsl : ViewGlsl(skip);

    private static string ViewGlsl(IReadOnlyCollection<string>? skip = null)
    {
        var layout = ViewLayout("");
        var b = new StringBuilder();
        b.Append("// yetiLitView: generated by Yeti (M23 A6c), the view constants of shader interface v2's engine mesh programs (set 1).\n");
        b.Append("#ifndef YETI_V2_LIT_GLSL\n#define YETI_V2_LIT_GLSL\n").Append(DefaultLimits);
        // A skipped name is a user record's macro already: its block member takes another name.
        b.Append(layout.BlockDeclaration(ShaderInterface2.FrameSet, 0, "yetiLitView", skip == null ? null : n => skip.Contains(n) ? "yetiUserView_" + n : n));
        foreach (var m in layout.Members)
            if (skip == null || !skip.Contains(m.Name)) b.Append("#define ").Append(m.Name).Append(" (yetiLitView.").Append(m.Name).Append(")\n");
        b.Append("#endif\n");
        return b.ToString();
    }

    internal const string DefaultLimits = """
        #ifndef MAX_DIRECTIONAL
        #define MAX_DIRECTIONAL 4
        #endif
        #ifndef MAX_POINT
        #define MAX_POINT 8
        #endif
        #ifndef MAX_SPOT
        #define MAX_SPOT 4
        #endif
        #ifndef MAX_SHADOW_SPOT
        #define MAX_SHADOW_SPOT 2
        #endif
        #ifndef MAX_SHADOW_POINT
        #define MAX_SHADOW_POINT 1
        #endif
        #ifndef MAX_CASCADES
        #define MAX_CASCADES 4
        #endif
        #ifndef MAX_PROBES
        #define MAX_PROBES 4
        #endif

        """;

    /// <summary>
    /// <c>yeti_platform.glsl</c> for the full tier's v2 mesh programs: the native v1 conventions (<c>YETI_V2_TARGET</c>,
    /// reverse-Z depth decoded by <c>yetiDepth</c>), with <c>flipFacing</c> from the view constants and <c>yetiFragCoord</c>
    /// through the draw record's flip, so a v2 program dithers, faces and decodes exactly as its v1 twin does in the same
    /// pass. <c>yetiNdcToUv</c> is the prelude's (the same text as the native v1 one).
    /// </summary>
    public const string Platform = """
        // yeti_platform.glsl for the engine's v2 mesh programs (M23 A6c), generated by Yeti: the native backend's conventions.
        #ifndef YETI_PLATFORM_GLSL
        #define YETI_PLATFORM_GLSL
        #include "yeti_v2_draw.glsl"
        #include "yeti_v2_lit.glsl"
        // YETI_V2_TARGET: the native backend's full tier (M23): reverse-Z depth targets, every camera image top row first.
        #define YETI_V2_TARGET 1
        float yetiDepth(float stored)
        {
            return 1.0 - stored;
        }
        #ifdef YETI_FRAGMENT
        vec4 yetiV2FragCoord()
        {
            vec2 flip = yetiDraw.yetiFragCoordFlip.xy;
            return vec4(gl_FragCoord.x, gl_FragCoord.y * flip.x + flip.y, yetiDepth(gl_FragCoord.z), gl_FragCoord.w);
        }
        #define yetiFragCoord yetiV2FragCoord
        bool yetiFrontFacing()
        {
            return gl_FrontFacing != (flipFacing != 0);
        }
        #endif
        #endif

        """;

    /// <summary>
    /// A record's include: the struct, how the stage reaches the draw's record, and a macro per member. The vertex and
    /// fragment stages read it as a uniform block (M23b B0a: set <see cref="RecordSet"/>, binding 0, std430 under
    /// <c>uniformBufferStandardLayout</c>, the record the draw binds with <see cref="ICommandListV2.SetDrawRecord"/>), which
    /// the GPU serves from its constant path; the other stages (task, mesh, compute) through a buffer reference at the
    /// address in push words <paramref name="addressWord"/> and the next.
    /// </summary>
    internal static string RecordGlsl(Std430Layout layout, string guard, string accessor, int addressWord, string extra, string[] skip, string prefix = "")
    {
        var b = new StringBuilder();
        b.Append("// ").Append(accessor).Append(": generated by Yeti (M23 A6c, M23b B0a), a record of shader interface v2's engine programs.\n");
        b.Append("#ifndef ").Append(guard).Append("\n#define ").Append(guard).Append('\n').Append(prefix);
        b.Append(layout.Declaration());
        b.Append("#if defined(YETI_VERTEX) || defined(YETI_FRAGMENT)\n");
        b.Append("layout(set = ").Append(RecordSet.ToString(CultureInfo.InvariantCulture)).Append(", binding = 0, std430) uniform ").Append(layout.Name)
            .Append("Block { ").Append(layout.Name).Append(' ').Append(accessor).Append("Uniform; };\n");
        b.Append("#define ").Append(accessor).Append(' ').Append(accessor).Append("Uniform\n");
        b.Append("#else\n");
        b.Append("layout(buffer_reference, std430, buffer_reference_align = 16) readonly restrict buffer ").Append(layout.Name).Append("Ref { ")
            .Append(layout.Name).Append(" record; };\n");
        b.Append("#define ").Append(accessor).Append(" (").Append(layout.Name).Append("Ref(yetiPushAddress(").Append(addressWord.ToString(CultureInfo.InvariantCulture))
            .Append(")).record)\n");
        b.Append("#endif\n");
        foreach (var m in layout.Members)
        {
            if (Array.IndexOf(skip, m.Name) >= 0) continue;
            b.Append("#define ").Append(m.Name).Append(" (").Append(accessor).Append('.').Append(m.Name).Append(")\n");
        }
        b.Append(extra).Append("#endif\n");
        return b.ToString();
    }

    /// <summary>The descriptor set of the draw record's uniform block (M23b B0a; set 0 the heap, set 1 the frame or view constants).</summary>
    public const int RecordSet = ShaderInterface2.RecordSet;

    /// <summary>
    /// The defines a v2 twin compiles with: the light limits, <c>YETI_GBUFFER</c> (its outputs and motion inputs, as the v1
    /// programs get on every non-GL device; passes without the G-buffer drop the extra outputs) and, for a skinned variant,
    /// <c>YETI_SKINNING</c>.
    /// </summary>
    public static string Defines(string lightDefines, bool skinned) =>
        lightDefines + "#define " + ShaderPreprocessor.GBufferDefine + " 1\n" + (skinned ? LitShader.SkinningDefine : "");

    /// <summary>
    /// The engine's v2 mesh programs at <paramref name="lightDefines"/> (name, vertex, fragment, defines), as
    /// <see cref="LitShader"/> and <see cref="DepthShaders"/> compile them on the full tier: what the native seed holds
    /// (<c>tools/sdl3-shader-seed</c>), with <see cref="Include"/> as the include resolver.
    /// </summary>
    public static IReadOnlyList<(string Name, string Vertex, string Fragment, string Defines)> Programs(string lightDefines)
    {
        string Read(string file) => LitShader.ReadResourceRaw(file);
        return
        [
            ("lit (v2)", Read("lit.vert"), Read("lit.frag"), Defines(lightDefines, false)),
            ("lit (skinned, v2)", Read("lit.vert"), Read("lit.frag"), Defines(lightDefines, true)),
            ("shadow (v2)", Read("shadow.vert"), Read("shadow.frag"), Defines(lightDefines, false)),
            ("shadow cutout (v2)", Read("shadow.vert"), Read("shadow_cutout.frag"), Defines(lightDefines, false)),
            ("shadow (skinned, v2)", Read("shadow.vert"), Read("shadow.frag"), Defines(lightDefines, true)),
        ];
    }

    /// <summary>
    /// Every v2 engine program of this interface at <paramref name="lightDefines"/> with its include resolver: the mesh
    /// programs (<see cref="Programs"/>) and since A6d the terrain's (lit and depth), the sky's (camera and capture) and
    /// the IBL filter. What the native seed holds.
    /// </summary>
    public static IReadOnlyList<(string Name, string Vertex, string Fragment, string Defines, Func<string, string?> Include)> AllPrograms(string lightDefines)
    {
        string Read(string file) => LitShader.ReadResourceRaw(file);
        var list = new List<(string, string, string, string, Func<string, string?>)>();
        foreach (var (name, vertex, fragment, defines) in Programs(lightDefines)) list.Add((name, vertex, fragment, defines, Include));
        list.Add(("terrain (v2)", Read("terrain.vert"), Read("terrain.frag"), Defines(lightDefines, false), Terrain.Include));
        list.Add(("terrain depth (v2)", Read("terrain.vert"), Read("shadow.frag"), Defines(lightDefines, false) + TerrainShadowPass, Terrain.Include));
        list.Add(("sky (v2)", Read("sky.vert"), Read("sky.frag"), Defines("", false), Sky.Include));
        list.Add(("sky capture (v2)", Read("sky.vert"), Read("sky.frag"), Defines("", false) + SkyRenderer.CaptureDefine, Sky.Include));
        list.Add(("ibl filter (v2)", Read("sky.vert"), Read("ibl_filter.frag"), Defines("", false), Ibl.Include));
        // M23b B5a: the foliage programs (FoliagePrograms).
        list.Add(("foliage (v2)", Read("foliage.vert"), Read("lit.frag"), Defines(lightDefines, false), Foliage.Include));
        list.Add(("foliage depth (v2)", Read("foliage.vert"), Read("shadow.frag"), Defines(lightDefines, false) + FoliagePrograms.ShadowDefine, Foliage.Include));
        list.Add(("foliage depth cutout (v2)", Read("foliage.vert"), Read("shadow_cutout.frag"), Defines(lightDefines, false) + FoliagePrograms.ShadowDefine,
            Foliage.Include));
        // M23b B5b: the decals' (DecalRenderer) and the impostors' programs (ImpostorRenderer).
        list.Add(("decal (v2)", Read("decal.vert"), Read("decal.frag"), Defines(lightDefines, false), Decal.Include));
        list.Add(("impostor (v2)", Read(ImpostorRenderer.VertexFile), Read("impostor.frag"), Defines(lightDefines, false), Impostor.Include));
        list.Add(("impostor depth (v2)", Read(ImpostorRenderer.VertexFile), Read("impostor_depth.frag"), Defines(lightDefines, false) + ImpostorRenderer.ShadowDefine,
            Impostor.Include));
        list.Add(("impostor bake (v2)", Read("impostor_bake.vert"), Read("impostor_bake.frag"), Defines("", false), ImpostorBake.Include));
        list.AddRange(BatchInterface2.Programs());
        return list;
    }

    /// <summary>The define of the terrain's depth-only variant (terrain.vert compiled for the shadow atlases).</summary>
    public const string TerrainShadowPass = "#define SHADOW_PASS 1\n";

    /// <summary>
    /// Compiles <paramref name="program"/>'s v2 twin on the attached device when it is at the full tier, and attaches it
    /// (<see cref="GpuProgram.V2"/>): <paramref name="vertexFile"/> and <paramref name="fragmentFile"/> are the v1
    /// program's embedded GLSL files, read as written (their v2 branches), compiled with <paramref name="extraDefines"/> too
    /// and reading <paramref name="draw"/>'s records (default <see cref="Mesh"/>). Nothing on other tiers (the program
    /// draws on v1 there) or for a fallback program. A twin that fails to compile is logged, and the program has no native
    /// form: the native device skips its draws, with a warning (M23b B5c part 2).
    /// </summary>
    public static bool AttachTwin(GpuProgram program, V2ProgramKind kind, bool skinned, string vertexFile, string fragmentFile, string lightDefines,
        string name, Microsoft.Extensions.Logging.ILogger? log, V2DrawInterface? draw = null, string extraDefines = "")
    {
        if (!program.Ok || !GpuInterop.HasDevice || GpuInterop.Device is not IGpuDevice2 { Caps2.IsFull: true }) return false;
        draw ??= Mesh;
        if (!AttachTwinSource(program, kind, skinned, LitShader.ReadResourceRaw(vertexFile), LitShader.ReadResourceRaw(fragmentFile), lightDefines, name, log, draw,
                extraDefines))
            return false;
        if (kind == V2ProgramKind.Lit) program.V2!.Source = (vertexFile, fragmentFile, Defines(lightDefines, skinned) + extraDefines, draw.Include, name);
        return true;
    }

    /// <summary>
    /// <see cref="AttachTwin"/> with the v2 program's GLSL given as text (<paramref name="vertex"/>, <paramref name="fragment"/>:
    /// M23b B5b, the editor's asset preview, whose sources live in the editor). A lit twin made this way has no ray-traced
    /// variant (<see cref="V2Twin.Source"/> stays null).
    /// </summary>
    public static bool AttachTwinSource(GpuProgram program, V2ProgramKind kind, bool skinned, string vertex, string fragment, string lightDefines, string name,
        Microsoft.Extensions.Logging.ILogger? log, V2DrawInterface? draw = null, string extraDefines = "")
    {
        if (!program.Ok || !GpuInterop.HasDevice || GpuInterop.Device is not IGpuDevice2 { Caps2.IsFull: true } device) return false;
        draw ??= Mesh;
        var result = device.CreateShader2(new ShaderDesc2(vertex, fragment, name, Defines(lightDefines, skinned) + extraDefines, draw.Include));
        if (!result.Ok)
        {
            if (log != null)
                Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(log, "The v2 variant of the {Name} shader failed to compile; the native device skips its draws. {Log}", name, result.Log);
            return false;
        }
        program.V2 = new V2Twin(result.Shader, kind, skinned, program, lightDefines, draw);
        return true;
    }

    /// <summary>The meshlet stages' shared include (M23 A7).</summary>
    public const string MeshletInclude = "yeti_meshlet.glsl";

    /// <summary>The define of the meshlet mesh stage's depth-only variant (the shadow programs' meshlet twins).</summary>
    public const string MeshletDepthDefine = "#define YETI_MESHLET_DEPTH 1\n";

    /// <summary>
    /// The engine's meshlet programs at <paramref name="lightDefines"/> (M23 A7: name, task, mesh, fragment, defines), as
    /// <see cref="AttachMeshletTwin"/> compiles them: the lit, shadow and cutout shadow twins' mesh-shader variants. What the
    /// native seed holds, with <see cref="Include"/>.
    /// </summary>
    public static IReadOnlyList<(string Name, string Task, string Mesh, string Fragment, string Defines)> MeshletPrograms(string lightDefines)
    {
        string Read(string file) => LitShader.ReadResourceRaw(file);
        var (task, mesh) = (Read("meshlet.task"), Read("meshlet.mesh"));
        return
        [
            ("lit (meshlets, v2)", task, mesh, Read("lit.frag"), Defines(lightDefines, false)),
            ("shadow (meshlets, v2)", task, mesh, Read("shadow.frag"), Defines(lightDefines, false) + MeshletDepthDefine),
            ("shadow cutout (meshlets, v2)", task, mesh, Read("shadow_cutout.frag"), Defines(lightDefines, false) + MeshletDepthDefine),
        ];
    }

    /// <summary>
    /// Compiles the mesh-shader variant of <paramref name="program"/>'s v2 twin (M23 A7, <see cref="V2Twin.Meshlet"/>):
    /// the meshlet task and mesh stages (the depth-only mesh stage for <see cref="V2ProgramKind.Depth"/>) with
    /// <paramref name="fragmentFile"/>, at <paramref name="lightDefines"/>. Only for a non-skinned mesh twin, on a device
    /// with mesh shaders, while meshlets are on (<see cref="GpuInterop.Meshlets"/>); a failed compile is logged and the twin
    /// keeps the classic path.
    /// </summary>
    public static bool AttachMeshletTwin(GpuProgram program, string fragmentFile, string lightDefines, string name, Microsoft.Extensions.Logging.ILogger? log)
    {
        if (program.V2 is not { Skinned: false } twin || !ReferenceEquals(twin.DrawInterface, Mesh) || twin.Kind == V2ProgramKind.Plain) return false;
        if (GpuInterop.Meshlets is not { Builds: true } || !GpuInterop.HasDevice || !GpuInterop.MeshShadersUsable(GpuInterop.Device)) return false;
        var device = (IGpuDevice2)GpuInterop.Device;
        var defines = Defines(lightDefines, false) + (twin.Kind == V2ProgramKind.Depth ? MeshletDepthDefine : "");
        var result = device.CreateShader2(new ShaderDesc2("", LitShader.ReadResourceRaw(fragmentFile), name, defines, Include,
            MeshSource: LitShader.ReadResourceRaw("meshlet.mesh"), TaskSource: LitShader.ReadResourceRaw("meshlet.task")));
        if (!result.Ok)
        {
            if (log != null)
                Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(log, "The meshlet variant of the {Name} shader failed to compile; it draws on the classic path. {Log}", name, result.Log);
            return false;
        }
        twin.Meshlet = result.Shader;
        return true;
    }

    /// <summary>The meshlet fallback's cull kernel (M23b B0).</summary>
    public const string MeshletCullFile = "meshlet_cull.comp";

    /// <summary>
    /// Compiles the meshlet compute fallback's cull kernel (M23b B0, <see cref="MeshletCullFile"/>) on a full-tier device
    /// that draws meshlets without mesh shaders (no mesh shaders, or <see cref="MeshletRendering.FallbackVariable"/>), while
    /// meshlets are on: null elsewhere, or when it fails (logged; meshes then keep the classic path).
    /// </summary>
    public static GpuShader? CompileMeshletCull(string lightDefines, Microsoft.Extensions.Logging.ILogger? log)
    {
        if (GpuInterop.Meshlets is not { Builds: true } || !GpuInterop.HasDevice || !GpuInterop.MeshletsSupported(GpuInterop.Device)
            || GpuInterop.MeshShadersUsable(GpuInterop.Device))
            return null;
        return CompileMeshletCull((IGpuDevice2)GpuInterop.Device, lightDefines, log);
    }

    /// <summary>Compiles the cull kernel on <paramref name="device"/> (tests call it directly); null when it fails (logged).</summary>
    public static GpuShader? CompileMeshletCull(IGpuDevice2 device, string lightDefines, Microsoft.Extensions.Logging.ILogger? log)
    {
        var result = device.CreateComputeShader2(new ComputeShaderDesc2(LitShader.ReadResourceRaw(MeshletCullFile), "meshlet cull (v2)", Defines(lightDefines, false), Include));
        if (result.Ok) return result.Shader;
        if (log != null)
            Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(log, "The meshlet cull kernel failed to compile; meshes draw on the classic path. {Log}", result.Log);
        return null;
    }

    /// <summary>Every member index of <paramref name="layout"/>.</summary>
    public static int[] AllMembers(Std430Layout layout) => [.. Enumerable.Range(0, layout.Members.Count)];

    /// <summary>The view constants' members, with yeti_lighting.glsl's default limits (the counts the defines replace).</summary>
    private static readonly RecordMember[] ViewMembers =
    [
        new("viewPos", UniformType.Vec3),
        new("viewDir", UniformType.Vec3),
        new("ambient", UniformType.Vec3),
        new("ambientGround", UniformType.Vec3),
        new("time", UniformType.Float),
        new("flipFacing", UniformType.Int),
        new("dirCount", UniformType.Int),
        new("pointCount", UniformType.Int),
        new("spotCount", UniformType.Int),
        new("fogEnabled", UniformType.Int),
        new("fogStart", UniformType.Float),
        new("fogEnd", UniformType.Float),
        new("fogColor", UniformType.Vec3),
        new("shadowLight", UniformType.Int),
        new("shadowCascades", UniformType.Int),
        new("shadowBlend", UniformType.Float),
        new("shadowDebug", UniformType.Int),
        new("shadowStrength", UniformType.Float),
        new("shadowDistance", UniformType.Float),
        new("shadowKernel", UniformType.Int),
        new("spotShadowCount", UniformType.Int),
        new("pointShadowCount", UniformType.Int),
        new("pointShadowScale", UniformType.Float),
        new("yetiLightModel", UniformType.Int),
        new("yetiProbeCount", UniformType.Int),
        new("yetiClustered", UniformType.Int),
        new("shadowAtlasTexel", UniformType.Vec2),
        new("localShadowTexel", UniformType.Vec2),
        new("cascadeSplits", UniformType.Vec4),
        new("localShadowGrid", UniformType.Vec4),
        new("localShadowBias", UniformType.Vec4),
        new("yetiIblParams", UniformType.Vec4),
        new("dirDirection", UniformType.Vec3, 4, "MAX_DIRECTIONAL"),
        new("dirColor", UniformType.Vec3, 4, "MAX_DIRECTIONAL"),
        new("pointPosition", UniformType.Vec3, 8, "MAX_POINT"),
        new("pointColor", UniformType.Vec3, 8, "MAX_POINT"),
        new("pointRange", UniformType.Float, 8, "MAX_POINT"),
        new("spotPosition", UniformType.Vec3, 4, "MAX_SPOT"),
        new("spotDirection", UniformType.Vec3, 4, "MAX_SPOT"),
        new("spotColor", UniformType.Vec3, 4, "MAX_SPOT"),
        new("spotRange", UniformType.Float, 4, "MAX_SPOT"),
        new("spotCone", UniformType.Vec2, 4, "MAX_SPOT"),
        new("cascadeVP", UniformType.Mat4, 4, "MAX_CASCADES"),
        new("cascadeRect", UniformType.Vec4, 4, "MAX_CASCADES"),
        new("cascadeBias", UniformType.Vec4, 4, "MAX_CASCADES"),
        new("spotShadowVP", UniformType.Mat4, 2, "MAX_SHADOW_SPOT"),
        new("spotShadowParams", UniformType.Vec4, 2, "MAX_SHADOW_SPOT"),
        new("pointShadowParams", UniformType.Vec4, 1, "MAX_SHADOW_POINT"),
        new("yetiProbeMin", UniformType.Vec4, 4, "MAX_PROBES"),
        new("yetiProbeMax", UniformType.Vec4, 4, "MAX_PROBES"),
        new("yetiProbeCenter", UniformType.Vec4, 4, "MAX_PROBES"),
        // M23b B2: ray-traced shadows (yeti_lighting.glsl's YETI_RT_SHADOWS variant); no v1 uniform, written by MeshDraw.
        new(RtScene, UniformType.IVec4),
        new(RtSun, UniformType.Vec4),
        new(RtLocal, UniformType.Vec4),
        new(RtFrame, UniformType.Vec4),
        new(RtFlags, UniformType.IVec4),
        // M23b B3a: ray-traced global illumination (yeti_lighting.glsl's YETI_RT_GI variant, yeti_gi.glsl); written by MeshDraw.
        new(GiVolume, UniformType.Vec4),
        new(GiCounts, UniformType.IVec4),
        new(GiCells, UniformType.IVec4),
        new(GiAtlas, UniformType.IVec4),
        new(GiBias, UniformType.Vec4),
        // M24 A4: the sun's contact shadows (yeti_lighting.glsl, v2 only); written by MeshDraw.
        new(ContactVP, UniformType.Mat4),
        new(Contact, UniformType.Vec4),
        new(ContactFade, UniformType.Vec4),
        new(ContactRow, UniformType.Vec4),
        new(ContactDepth, UniformType.IVec4),
    ];

    /// <summary>
    /// The view constants of the sun's contact shadows (M24 A4; yeti_lighting.glsl's <c>yetiContactShadow</c>): last
    /// frame's world-to-clip matrix as drawn; the length, thickness, intensity and steps; the fade start and end and the
    /// frame's jitter offset; the row of last frame's view matrix that gives a linear depth; and last frame's linear depth
    /// (its combined slot, width, height, and 1 while on). <see cref="MeshDraw"/> writes them; zero is off.
    /// </summary>
    public const string ContactVP = "yetiContactVP", Contact = "yetiContact", ContactFade = "yetiContactFade", ContactRow = "yetiContactRow",
        ContactDepth = "yetiContactDepth";

    /// <summary>
    /// The view constants of ray-traced shadows (M23b B2; yeti_lighting.glsl): the top level's and the records' addresses;
    /// the sun's cone, rays, distance and filter; the local lights' radius, rays and strength; the frame's noise offset; the
    /// blue-noise slot and which lights trace. No v1 program has them: <see cref="MeshDraw"/> writes them after the copy.
    /// </summary>
    public const string RtScene = "yetiRtScene", RtSun = "yetiRtSun", RtLocal = "yetiRtLocal", RtFrame = "yetiRtFrame", RtFlags = "yetiRtFlags";

    /// <summary>The defines of a lit twin's ray-traced shadows variant (M23b B2).</summary>
    public const string RayTracedShadowsDefines = "#define YETI_RAY_QUERY 1\n#define YETI_RT_SHADOWS 1\n";

    /// <summary>
    /// The view constants of ray-traced global illumination (M23b B3a; yeti_gi.glsl's <c>YetiGi</c>): the first probe's
    /// position and the spacing; the counts and atlas tiles per row; the first probe's world cell and 1 while on; the
    /// atlases' combined slots; the biases, the intensity and the visibility's distance. <see cref="MeshDraw"/> writes them.
    /// </summary>
    public const string GiVolume = "yetiGiVolume", GiCounts = "yetiGiCounts", GiCells = "yetiGiCells", GiAtlas = "yetiGiAtlas", GiBias = "yetiGiBias";

    /// <summary>The defines a lit twin's ray-traced global illumination adds (M23b B3a): the probes, no ray queries.</summary>
    public const string RayTracedGlobalIlluminationDefines = "#define YETI_RT_GI 1\n";

    /// <summary>The defines of ray-traced variant <paramref name="variant"/> (<see cref="V2Twin.ShadowsVariant"/> and <see cref="V2Twin.GlobalIlluminationVariant"/> bits).</summary>
    public static string RayTracedDefines(int variant) => variant switch
    {
        V2Twin.ShadowsVariant => RayTracedShadowsDefines,
        V2Twin.GlobalIlluminationVariant => RayTracedGlobalIlluminationDefines,
        _ => RayTracedShadowsDefines + RayTracedGlobalIlluminationDefines,
    };

    /// <summary>A ray-traced variant's name in shader names and logs.</summary>
    public static string RayTracedName(int variant) => variant switch
    {
        V2Twin.ShadowsVariant => "ray-traced shadows",
        V2Twin.GlobalIlluminationVariant => "ray-traced GI",
        _ => "ray-traced shadows and GI",
    };
}

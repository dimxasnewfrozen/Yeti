using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Yeti.Backend;

namespace Yeti.Graphics;

/// <summary>How a user shader file (<see cref="Shaders"/>) is written (M23b B5c, D-077 Q5).</summary>
internal enum UserShaderForm
{
    /// <summary>
    /// GLSL 330 with loose <c>uniform</c> declarations and texture units: the form before M23b. Deprecated in M23b (it
    /// logs a warning once) and removed no earlier than M24; on the native backend it draws through a compatibility
    /// rewrite (<see cref="UserShaders2"/>).
    /// </summary>
    Glsl330,

    /// <summary>
    /// Shader interface v2 (<c>#version 460</c>): parameters declared with <c>YETI_UNIFORM</c>,
    /// <c>YETI_UNIFORM_ARRAY</c> and <c>YETI_TEXTURE</c>, clip positions through <c>yetiClip</c> or
    /// <c>yetiClipPosition</c>. Compiles natively on the native backend and as GLSL 330 on SDL3 and raylib.
    /// </summary>
    Interface2,
}

/// <summary>
/// User shaders on the native full tier (M23b B5c, D-077 Q5): a user's screen or surface shader (<see cref="Shaders"/>)
/// gets a v2 twin like the engine's own programs, so it draws through contract v2 with no v1 path on the device.
/// <list type="bullet">
/// <item><b>Its declarations</b> (<see cref="Declarations"/>): GLSL 330's loose <c>uniform</c>s, or interface v2's
/// <c>YETI_UNIFORM(type, name)</c>, <c>YETI_UNIFORM_ARRAY(type, name, count)</c> and <c>YETI_TEXTURE(name)</c>.</item>
/// <item><b>The v2 text</b> (<see cref="ForV2"/>): the declarations removed (each name becomes a macro over the draw
/// record), the <c>#version</c> line replaced by the twin's <c>yeti_platform.glsl</c>; GLSL 330 also gets v1's discard
/// (demote, which keeps a discarded pixel's quad as SPIR-V 1.0's <c>OpKill</c> did) and, in an own vertex shader, v1's
/// 0..1 depth fix-up after its <c>main</c>.</item>
/// <item><b>The record</b> (<see cref="SurfaceFamily"/>, <see cref="ScreenFamily"/>): every uniform the user declares is a
/// member of the draw record copied from the v1 program's block at each draw, exactly the values the v1 program would
/// read (the engine keeps writing that block); names the mesh record already carries (matrices, <c>colDiffuse</c>, the
/// surface values) and the engine's samplers keep their engine macros; the user's samplers read the combined heap slot of
/// the v1 unit the program's reflection gives them.</item>
/// <item><b>The v1 text</b> (<see cref="ForV1"/>) for SDL3 and raylib: GLSL 330 unchanged; interface v2 turned into
/// GLSL 330 (<c>uniform</c> declarations, <c>yetiClip</c> as the identity), so the device compiles it as before.</item>
/// </list>
/// </summary>
internal static partial class UserShaders2
{
    /// <summary>Where the migration guide lives (the warning names it).</summary>
    public const string GuidePath = "docs/guides/shader-migration.md";

    /// <summary>The version line of interface v2's form.</summary>
    public const string Version2 = "#version 460";

    /// <summary>
    /// The one-time warning a GLSL 330 user shader logs (on every backend; D-077 Q5: deprecated in M23b, removed no
    /// earlier than M24).
    /// </summary>
    public static string DeprecationMessage(string path) =>
        $"'{path}' is a GLSL 330 shader: deprecated since M23b and removed no earlier than M24. Port it to shader interface v2 "
        + $"(#version 460, YETI_UNIFORM / YETI_TEXTURE declarations, yetiClip); see the shader migration guide ({GuidePath}).";

    private static readonly HashSet<string> Warned = new(StringComparer.Ordinal);

    /// <summary>Whether <paramref name="path"/>'s deprecation warning is still to be logged in this process (true once per path).</summary>
    public static bool WarnOnce(string path)
    {
        lock (Warned) return Warned.Add(path);
    }

    [GeneratedRegex(@"^[ \t]*#[ \t]*version[ \t]+(\d+)[^\n]*", RegexOptions.Multiline)]
    private static partial Regex VersionRegex();

    /// <summary>The form of a user stage's source: interface v2 when its <c>#version</c> is 460 or above, else GLSL 330.</summary>
    public static UserShaderForm FormOf(string source) =>
        VersionRegex().Match(source) is { Success: true } m && int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) >= 460
            ? UserShaderForm.Interface2
            : UserShaderForm.Glsl330;

    /// <summary>One uniform a user stage declares.</summary>
    /// <param name="Type">The GLSL type name (<c>vec4</c>, <c>sampler2D</c>).</param>
    /// <param name="Name">The name.</param>
    /// <param name="Count">The array size as written (a number or a <c>#define</c>d name), or null.</param>
    /// <param name="Start">Where the declaration starts in the source.</param>
    /// <param name="Length">Its length (a GLSL 330 statement with several names: the whole statement, on its first name).</param>
    internal readonly record struct Declaration(string Type, string Name, string? Count, int Start, int Length)
    {
        /// <summary>Whether it is a texture.</summary>
        public bool IsSampler => Type.StartsWith("sampler", StringComparison.Ordinal);
    }

    [GeneratedRegex(@"^[ \t]*uniform\s+(?:(?:lowp|mediump|highp)\s+)?(\w+)\s+([^;{}]+);", RegexOptions.Multiline)]
    private static partial Regex UniformRegex();

    [GeneratedRegex(@"^\s*(\w+)\s*(?:\[\s*(\w+)\s*\])?\s*(?:=[^,]*)?$")]
    private static partial Regex DeclaratorRegex();

    [GeneratedRegex(@"\bYETI_UNIFORM\s*\(\s*(\w+)\s*,\s*(\w+)\s*\)[ \t]*;?|\bYETI_UNIFORM_ARRAY\s*\(\s*(\w+)\s*,\s*(\w+)\s*,\s*(\w+)\s*\)[ \t]*;?|\bYETI_TEXTURE\s*\(\s*(\w+)\s*\)[ \t]*;?")]
    private static partial Regex Interface2Regex();

    [GeneratedRegex(@"^[ \t]*#[ \t]*define[ \t]+(\w+)[ \t]+(\d+)[ \t]*$", RegexOptions.Multiline)]
    private static partial Regex DefineRegex();

    [GeneratedRegex(@"\bvoid\s+main\s*\(\s*(?:void\s*)?\)")]
    private static partial Regex MainRegex();

    [GeneratedRegex(@"\bdiscard\b")]
    private static partial Regex DiscardRegex();

    /// <summary>
    /// The uniforms <paramref name="source"/> declares in its <paramref name="form"/>, in order (comments ignored; every
    /// declaration counts, whatever the preprocessor would keep).
    /// </summary>
    /// <exception cref="InvalidDataException">A GLSL 330 declaration whose names can't be read.</exception>
    public static List<Declaration> Declarations(string source, UserShaderForm form)
    {
        var code = BlankComments(source);
        var list = new List<Declaration>();
        if (form == UserShaderForm.Interface2)
        {
            foreach (Match m in Interface2Regex().Matches(code))
            {
                if (m.Groups[1].Success) list.Add(new Declaration(m.Groups[1].Value, m.Groups[2].Value, null, m.Index, m.Length));
                else if (m.Groups[3].Success) list.Add(new Declaration(m.Groups[3].Value, m.Groups[4].Value, m.Groups[5].Value, m.Index, m.Length));
                else list.Add(new Declaration("sampler2D", m.Groups[6].Value, null, m.Index, m.Length));
            }
            return list;
        }
        foreach (Match m in UniformRegex().Matches(code))
        {
            var first = true;
            foreach (var part in m.Groups[2].Value.Split(','))
            {
                var d = DeclaratorRegex().Match(part);
                if (!d.Success) throw new InvalidDataException($"Can't read the uniform declaration '{m.Value.Trim()}'.");
                list.Add(new Declaration(m.Groups[1].Value, d.Groups[1].Value, d.Groups[2].Success ? d.Groups[2].Value : null, first ? m.Index : m.Index + m.Length, first ? m.Length : 0));
                first = false;
            }
        }
        return list;
    }

    /// <summary>
    /// The text a v1 device compiles: GLSL 330 unchanged (SDL3 and raylib see exactly what they saw before B5c); interface
    /// v2 with <c>#version 330</c> and its declarations written as GLSL 330 <c>uniform</c>s (<c>yetiClip</c> comes from
    /// <see cref="V1Defines"/>).
    /// </summary>
    public static string ForV1(string source)
    {
        if (FormOf(source) == UserShaderForm.Glsl330) return source;
        var b = new StringBuilder(source);
        var declarations = Declarations(source, UserShaderForm.Interface2);
        for (var i = declarations.Count - 1; i >= 0; i--)
        {
            var d = declarations[i];
            var text = d.Count == null ? $"uniform {d.Type} {d.Name};" : $"uniform {d.Type} {d.Name}[{d.Count}];";
            b.Remove(d.Start, d.Length).Insert(d.Start, text);
        }
        var version = VersionRegex().Match(b.ToString());
        b.Remove(version.Index, version.Length).Insert(version.Index, "#version 330");
        return b.ToString();
    }

    /// <summary>The defines a v1 compile of a user stage adds (interface v2's <c>yetiClip</c> is the identity there).</summary>
    public const string V1Defines = "#define yetiClip(p) (p)\n";

    /// <summary>
    /// The text the twin compiles from a user stage (see the class remarks). <paramref name="ownVertex"/>: a GLSL 330
    /// vertex stage the user wrote (it gets v1's depth fix-up after its <c>main</c>).
    /// </summary>
    public static string ForV2(string source, ShaderStage stage, bool ownVertex)
    {
        var form = FormOf(source);
        var b = new StringBuilder(source);
        foreach (var d in Declarations(source, form))
            for (var i = d.Start; i < d.Start + d.Length; i++)
                if (b[i] != '\n') b[i] = ' ';
        var text = b.ToString();
        var header = new StringBuilder();
        if (form == UserShaderForm.Glsl330 && stage == ShaderStage.Fragment && DiscardRegex().IsMatch(BlankComments(text)))
            header.Append("#extension GL_EXT_demote_to_helper_invocation : require\n#define discard demote\n");
        header.Append("#include \"").Append(ShaderPreprocessor.PlatformInclude).Append('"');
        var version = VersionRegex().Match(text);
        text = version.Success ? text.Remove(version.Index, version.Length).Insert(version.Index, header.ToString()) : header + "\n" + text;
        if (form != UserShaderForm.Glsl330 || stage != ShaderStage.Vertex || !ownVertex) return text;
        var renamed = MainRegex().Replace(text, "void yeti_compat_main()", 1);
        if (renamed == text) throw new InvalidDataException("The vertex shader has no main().");
        return renamed + (renamed.EndsWith('\n') ? "" : "\n") + """
            void main()
            {
                yeti_compat_main();
                // M23b B5c: v1's 0..1 depth fix-up (what the SDL3 toolchain's v1 wrapper applies), so the twin stores what its v1 program stores.
                gl_Position.z = (gl_Position.z + gl_Position.w) * 0.5;
            }

            """;
    }

    /// <summary><paramref name="source"/> with its comments replaced by spaces (newlines kept), so offsets stay the same.</summary>
    internal static string BlankComments(string source)
    {
        var b = new StringBuilder(source);
        for (var i = 0; i < b.Length - 1; i++)
        {
            if (b[i] != '/') continue;
            if (b[i + 1] == '/')
            {
                while (i < b.Length && b[i] != '\n') b[i++] = ' ';
            }
            else if (b[i + 1] == '*')
            {
                b[i] = b[i + 1] = ' ';
                i += 2;
                while (i < b.Length && !(b[i] == '*' && i + 1 < b.Length && b[i + 1] == '/'))
                {
                    if (b[i] != '\n') b[i] = ' ';
                    i++;
                }
                if (i < b.Length) b[i] = ' ';
                if (i + 1 < b.Length) b[i + 1] = ' ';
            }
        }
        return b.ToString();
    }

    // ---------------------------------------------------------------- records

    /// <summary>The engine samplers the mesh record's <see cref="LitInterface2.DrawTextures"/> already names (by v1 unit).</summary>
    private static readonly HashSet<string> EngineSamplers = new(StringComparer.Ordinal)
    {
        "texture0", "yetiMetalnessMap", "yetiNormalMap", "yetiRoughnessMap", "yetiOcclusionMap", "yetiEmissionMap", "yetiMotionData", "yetiPrevBones",
        "yetiSsr", "yetiIbl", "yetiBones", "shadowMap", "localShadowMap",
    };

    /// <summary>
    /// <c>yetiClip</c> for interface v2's vertex stages on the full tier: v1's 0..1 depth fix-up on the renderer's v1
    /// matrices (what <c>yetiClipPosition</c> applies too).
    /// </summary>
    private const string ClipGlsl = """
        // yetiClip: generated by Yeti (M23b B5c), a user vertex stage's clip position from the renderer's matrices.
        #if defined(YETI_VERTEX) && !defined(YETI_USER_CLIP)
        #define YETI_USER_CLIP 1
        vec4 yetiClip(vec4 p)
        {
            p.z = (p.z + p.w) * 0.5;
            return p;
        }
        #endif

        """;

    /// <summary>
    /// The draw record of a user surface shader's twin (mesh, lit or depth): the mesh record, then each uniform the user's
    /// stages declare (<paramref name="declarations"/>) that the mesh record doesn't carry, copied from the v1 block; the
    /// user's samplers read the combined heap slot of the v1 unit <paramref name="reflection"/> gives them. Array sizes
    /// may be numbers or <c>#define</c>d names (from <paramref name="defines"/>, the sources' own <c>#define</c>s, or the
    /// light limits' defaults). Also returns the names the view constants' include must leave to the record.
    /// </summary>
    /// <exception cref="NotSupportedException">A uniform type a record can't hold, a sampler that isn't a <c>sampler2D</c>, or an array size that can't be read.</exception>
    public static V2DrawInterface SurfaceFamily(string name, IReadOnlyList<Declaration> declarations, ShaderReflection reflection, string defines,
        IEnumerable<string> sources, out HashSet<string> recordNames)
    {
        var limits = Limits(defines, sources);
        var members = new List<RecordMember>(LitInterface2.DrawLayout.Members);
        var fromBlock = new List<string>(LitInterface2.SurfaceFromBlock);
        var extra = new StringBuilder(LitInterface2.DrawTextures);
        extra.Append("// The user shader's own names (M23b B5c).\n");
        var skip = new List<string>(LitInterface2.DrawSkip);
        recordNames = new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var d in declarations)
        {
            if (!seen.Add(d.Name)) continue;
            if (d.IsSampler)
            {
                if (EngineSamplers.Contains(d.Name)) continue;
                Sampler(d, name);
                var unit = reflection.FindTexture(d.Name);
                extra.Append("#define ").Append(d.Name).Append(" yetiDrawTexture(").Append(Math.Max(0, unit).ToString(CultureInfo.InvariantCulture)).Append(")\n");
                continue;
            }
            if (LitInterface2.DrawLayout.IndexOf(d.Name) >= 0) continue;
            if (d.Name == "terrainChunk" && d.Type == "vec2" && d.Count == null)
            {
                // M23 A6d: a terrain draw carries its chunk's first sample in push words 2-3, not in a record.
                extra.Append("#define terrainChunk vec2(yetiPushF32(2), yetiPushF32(3))\n");
                continue;
            }
            members.Add(Member(d, limits, name));
            fromBlock.Add(d.Name);
            recordNames.Add(d.Name);
            if (d.Type == "bool")
            {
                skip.Add(d.Name);
                extra.Append("#define ").Append(d.Name).Append(" (yetiDraw.").Append(d.Name).Append(" != 0)\n");
            }
        }
        return new V2DrawInterface(name, new Std430Layout("YetiDrawRecord", members), fromBlock, extra.ToString(), [.. skip]);
    }

    /// <summary>
    /// The draw record of a user screen shader's twin (a batch family, <see cref="BatchInterface2"/>): the full-screen
    /// vertex shader's <c>mvp</c>, then each uniform the user declares, copied from the v1 block; the samplers by slot in
    /// declaration order (the v1 unit of each is the program's, <see cref="V2Twin.SamplerUnits"/>).
    /// </summary>
    /// <exception cref="NotSupportedException">As for <see cref="SurfaceFamily"/>, or more than <see cref="LitInterface2.Units"/> samplers.</exception>
    public static V2DrawInterface ScreenFamily(string name, IReadOnlyList<Declaration> declarations, string defines, IEnumerable<string> sources)
    {
        var limits = Limits(defines, sources);
        var members = new List<RecordMember> { new("mvp", UniformType.Mat4) };
        var fromBlock = new List<string> { "mvp" };
        var skip = new List<string> { "yetiTextures", "yetiFragCoordFlip" };
        var extra = new StringBuilder();
        extra.Append("// The program's samplers by slot: combined heap slots, each with the sampler its v1 unit gave it (M23b B5c).\n");
        extra.Append("#define yetiDrawTexture(slot) yetiHeapCombined[yetiDraw.yetiTextures[slot]]\n");
        var samplers = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal) { "mvp", "yetiFragCoordFlip", "flipFacing" };
        foreach (var d in declarations)
        {
            if (!seen.Add(d.Name)) continue;
            if (d.IsSampler)
            {
                Sampler(d, name);
                if (samplers.Count == LitInterface2.Units) throw new NotSupportedException($"{name}: more than {LitInterface2.Units} samplers.");
                extra.Append("#define ").Append(d.Name).Append(" yetiDrawTexture(").Append(samplers.Count.ToString(CultureInfo.InvariantCulture)).Append(")\n");
                samplers.Add(d.Name);
                continue;
            }
            members.Add(Member(d, limits, name));
            fromBlock.Add(d.Name);
            if (d.Type == "bool")
            {
                skip.Add(d.Name);
                extra.Append("#define ").Append(d.Name).Append(" (yetiDraw.").Append(d.Name).Append(" != 0)\n");
            }
        }
        members.Add(new RecordMember("yetiFragCoordFlip", UniformType.Vec4));
        members.Add(new RecordMember("yetiTextures", UniformType.Int, LitInterface2.Units));
        return new V2DrawInterface(name, new Std430Layout("YetiDrawRecord", members), fromBlock, extra.ToString(), [.. skip], BatchInterface2.Platform + ClipGlsl,
            [.. samplers]);
    }

    private static void Sampler(in Declaration d, string name)
    {
        if (d.Type != "sampler2D") throw new NotSupportedException($"{name}: the {d.Type} '{d.Name}' has no v2 form (only sampler2D).");
        if (d.Count != null) throw new NotSupportedException($"{name}: the sampler array '{d.Name}' has no v2 form.");
    }

    private static RecordMember Member(in Declaration d, Dictionary<string, int> limits, string name)
    {
        var type = GlslDeclarations.TypeOf(d.Type) ?? throw new NotSupportedException($"{name}: the uniform '{d.Name}' of type {d.Type} has no v2 form.");
        _ = Std430Layout.SizeAlign(type); // throws for a type a record can't hold
        if (d.Count == null) return new RecordMember(d.Name, type);
        if (int.TryParse(d.Count, NumberStyles.None, CultureInfo.InvariantCulture, out var n)) return new RecordMember(d.Name, type, Math.Max(1, n));
        if (!limits.TryGetValue(d.Count, out var count))
            throw new NotSupportedException($"{name}: the size '{d.Count}' of the uniform array '{d.Name}' isn't a number or a #define the engine can read.");
        return new RecordMember(d.Name, type, Math.Max(1, count), d.Count);
    }

    /// <summary>The <c>#define NAME number</c>s an array size may name: the light limits' defaults, the sources', then <paramref name="defines"/>.</summary>
    private static Dictionary<string, int> Limits(string defines, IEnumerable<string> sources)
    {
        var limits = LitInterface2.Limits(LitInterface2.DefaultLimits.Replace("#ifndef", "//", StringComparison.Ordinal).Replace("#endif", "//", StringComparison.Ordinal));
        foreach (var source in sources)
            foreach (Match m in DefineRegex().Matches(BlankComments(source)))
                limits[m.Groups[1].Value] = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
        foreach (var (k, v) in LitInterface2.Limits(defines)) limits[k] = v;
        return limits;
    }

    // ---------------------------------------------------------------- twins

    /// <summary>yeti_vertex.glsl's fix-up in <c>yetiClipPosition</c>, which a GLSL 330 vertex stage's twin applies after its main instead.</summary>
    private const string VertexFixUp = "    p.z = (p.z + p.w) * 0.5;\n";

    /// <summary>
    /// yeti_vertex.glsl for a GLSL 330 user vertex stage's twin: <c>yetiClipPosition</c> without v1's depth fix-up, which
    /// the twin's <c>main</c> applies to whatever the stage wrote (<see cref="ForV2"/>).
    /// </summary>
    internal static string CompatVertexInclude()
    {
        var text = LitShader.ReadResourceRaw("yeti_vertex.glsl");
        var at = text.IndexOf(VertexFixUp, StringComparison.Ordinal);
        if (at < 0) throw new InvalidOperationException("yeti_vertex.glsl's yetiClipPosition no longer has the fix-up the user shaders' twins remove.");
        return text.Remove(at, VertexFixUp.Length);
    }

    /// <summary>
    /// The include resolver of a user surface twin: its record, the view constants without the user's own names, the
    /// mesh programs' <c>yeti_platform.glsl</c> plus <c>yetiClip</c>, and (a GLSL 330 own vertex stage) yeti_vertex.glsl
    /// without its fix-up; the rest as the engine's twins resolve them.
    /// </summary>
    internal static Func<string, string?> SurfaceInclude(V2DrawInterface family, IReadOnlyCollection<string> recordNames, bool compatVertex)
    {
        var lit = LitInterface2.LitGlslWithout(recordNames);
        var platform = LitInterface2.Platform + ClipGlsl;
        var vertex = compatVertex ? CompatVertexInclude() : null;
        return name => name switch
        {
            LitInterface2.LitInclude => lit,
            ShaderPreprocessor.PlatformInclude => platform,
            "yeti_vertex.glsl" when vertex != null => vertex,
            _ => family.Include(name),
        };
    }

    /// <summary>
    /// The v2 program of a user surface shader's variant and its record family (no device needed: tests compile it with the
    /// toolchain alone): <paramref name="vertex"/> is the user's own vertex stage (null: the built-in lit one),
    /// <paramref name="fragment"/> the user's fragment stage (null for a shadow variant: the built-in depth fragment
    /// shader), <paramref name="reflection"/> the v1 program's (its samplers' units).
    /// </summary>
    /// <exception cref="NotSupportedException">The record can't hold a declaration (see <see cref="SurfaceFamily"/>).</exception>
    /// <exception cref="InvalidDataException">A declaration or the vertex stage's main can't be read.</exception>
    public static (ShaderDesc2 Desc, V2DrawInterface Family) SurfaceDesc(string? vertex, string? fragment, bool shadow, bool skinned, string lightDefines, string name,
        ShaderReflection reflection)
    {
        var sources = new List<string>(2);
        var declarations = new List<Declaration>();
        if (vertex != null)
        {
            sources.Add(vertex);
            declarations.AddRange(Declarations(vertex, FormOf(vertex)));
        }
        if (fragment != null)
        {
            sources.Add(fragment);
            declarations.AddRange(Declarations(fragment, FormOf(fragment)));
        }
        var defines = LitInterface2.Defines(lightDefines, skinned) + (shadow ? ShadowDefine : "");
        var family = SurfaceFamily(name + " (v2)", declarations, reflection, defines, sources, out var recordNames);
        var compatVertex = vertex != null && FormOf(vertex) == UserShaderForm.Glsl330;
        var vertex2 = vertex != null ? ForV2(vertex, ShaderStage.Vertex, ownVertex: true) : LitShader.ReadResourceRaw("lit.vert");
        var fragment2 = fragment != null ? ForV2(fragment, ShaderStage.Fragment, ownVertex: false) : LitShader.ReadResourceRaw("shadow.frag");
        return (new ShaderDesc2(vertex2, fragment2, name + " (v2)", defines, SurfaceInclude(family, recordNames, compatVertex)), family);
    }

    /// <summary>The v2 program of a user screen shader (<paramref name="fragment"/> over the full-screen vertex shader) and its record family.</summary>
    /// <exception cref="NotSupportedException">The record can't hold a declaration (see <see cref="ScreenFamily"/>).</exception>
    /// <exception cref="InvalidDataException">A declaration can't be read.</exception>
    public static (ShaderDesc2 Desc, V2DrawInterface Family) ScreenDesc(string fragment, string name)
    {
        var family = ScreenFamily(name + " (v2)", Declarations(fragment, FormOf(fragment)), "", [fragment]);
        return (new ShaderDesc2(LitShader.ReadResourceRaw(BatchInterface2.PostVertex), ForV2(fragment, ShaderStage.Fragment, ownVertex: false), name + " (v2)",
            LitInterface2.Defines("", false), family.Include), family);
    }

    /// <summary>
    /// Compiles and attaches the v2 twin of a user surface shader's variant (<paramref name="program"/>, compiled on v1 from
    /// the same sources; see <see cref="SurfaceDesc"/>) when <paramref name="on"/> is at the full tier. False (with the
    /// reason in <paramref name="log"/>, empty where the device isn't at the full tier) when there is no twin.
    /// </summary>
    public static bool AttachSurface(IGpuDevice on, GpuProgram program, string? vertex, string? fragment, bool shadow, bool skinned, string lightDefines, string name,
        out string log)
    {
        log = "";
        if (!program.Ok || on is not IGpuDevice2 { Caps2.IsFull: true } device) return false;
        try
        {
            var (desc, family) = SurfaceDesc(vertex, fragment, shadow, skinned, lightDefines, name, program.Reflection);
            return Attach(device, program, desc, family, shadow ? V2ProgramKind.Depth : V2ProgramKind.Lit, skinned, lightDefines, out log);
        }
        catch (Exception e) when (e is NotSupportedException or InvalidDataException)
        {
            log = e.Message;
            return false;
        }
    }

    /// <summary>The define of a surface shader's shadow variant (its own vertex stage with <c>SHADOW_PASS</c>).</summary>
    public const string ShadowDefine = "#define SHADOW_PASS 1\n";

    /// <summary>
    /// Compiles and attaches the v2 twin of a user screen shader (<paramref name="program"/>, compiled on v1 from
    /// <paramref name="fragment"/>; see <see cref="ScreenDesc"/>) when <paramref name="on"/> is at the full tier. False
    /// (with the reason in <paramref name="log"/>, empty where the device isn't at the full tier) when there is no twin.
    /// </summary>
    public static bool AttachScreen(IGpuDevice on, GpuProgram program, string fragment, string name, out string log)
    {
        log = "";
        if (!program.Ok || on is not IGpuDevice2 { Caps2.IsFull: true } device) return false;
        try
        {
            var (desc, family) = ScreenDesc(fragment, name);
            return Attach(device, program, desc, family, V2ProgramKind.Plain, false, "", out log);
        }
        catch (Exception e) when (e is NotSupportedException or InvalidDataException)
        {
            log = e.Message;
            return false;
        }
    }

    private static bool Attach(IGpuDevice2 device, GpuProgram program, in ShaderDesc2 desc, V2DrawInterface family, V2ProgramKind kind, bool skinned,
        string lightDefines, out string log)
    {
        var result = device.CreateShader2(desc);
        log = result.Log;
        if (!result.Ok) return false;
        program.V2 = new V2Twin(result.Shader, kind, skinned, program, lightDefines, family);
        return true;
    }

    /// <summary>
    /// The error of a user shader that has no native form (M23b B5c part 2): its twin couldn't be made (<paramref name="log"/>
    /// from <see cref="AttachSurface"/> or <see cref="AttachScreen"/>), and the native device has no v1 drawing path. It
    /// names the shader and the migration guide.
    /// </summary>
    public static string NoNativeForm(string name, string log) =>
        $"'{name}' has no native form on the Vulkan backend, which has no GLSL 330 drawing path since M23b ({log}). Draws with it are skipped; "
        + $"port it to shader interface v2 as the shader migration guide describes ({GuidePath}), or run on the sdl3 or raylib backend.";

    /// <summary>
    /// Fails a variant whose twin couldn't be made on the native full tier: releases <paramref name="program"/> (the v1
    /// program, which can't draw there) and returns null with <see cref="NoNativeForm"/> in <paramref name="error"/>.
    /// </summary>
    public static GpuProgram? Untranslatable(GpuProgram program, string name, string log, out string error)
    {
        program.Release();
        error = NoNativeForm(name, log);
        return null;
    }

    /// <summary>For an <see cref="ILogger"/>.</summary>
    public static Action<string>? Warn(ILogger? log) => log == null ? null : message => log.LogWarning("{Message}", message);
}

using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Yeti.Backend;

/// <summary>A shader stage.</summary>
internal enum ShaderStage
{
    /// <summary>The vertex stage.</summary>
    Vertex,

    /// <summary>The fragment stage.</summary>
    Fragment,
}

/// <summary>
/// Prepares GLSL 330 source for <see cref="IGpuDevice.CreateShader"/> (docs/design/backend-abstraction.md 3.1, D-073),
/// the same way for every backend and for engine and user shaders alike:
/// <list type="number">
///   <item>the stage's define (<c>YETI_VERTEX</c> or <c>YETI_FRAGMENT</c>) and the caller's defines go right after the
///   <c>#version</c> line;</item>
///   <item><c>#include "name"</c> lines are expanded, recursively and once per name (repeats become empty lines);
///   <c>yeti_platform.glsl</c> is generated from the device's <see cref="GpuConventions"/>, other names come from the
///   caller, and names nobody knows are left for the GLSL compiler to reject;</item>
///   <item>vertex inputs with a known name (<see cref="AttributeLocations"/>) and no layout get
///   <c>layout(location = N)</c>, the numbers raylib binds, so no backend depends on link-time binding;</item>
///   <item><c>main</c> is renamed <see cref="UserMain"/> and called from a new <c>main</c>: a place for per-backend
///   fix-ups (SDL3: clip Y negated and clip depth mapped to 0..1), empty on GL;</item>
///   <item>on every backend but GL, a <c>#line</c> directive follows each piece of injected text (the defines, each
///   include), so compiler errors name the user's own line (see <see cref="LineDirectives"/>).</item>
///   <item>M22 S4 (D-076): on every backend but GL, <see cref="GBufferDefine"/> is defined in both stages, and a fragment
///   shader with one colour output and no output locations of its own writes zero to the G-buffer-lite targets at
///   locations 1 and 2 (<see cref="GBufferLocations"/>) after its own <c>main</c>, so it draws correctly into a camera
///   pass with motion-vector and surface targets (zero velocity is "camera motion only", zero surface is "no screen-space
///   reflection"). Blended pipelines leave those targets as they are: a zero output has zero alpha.</item>
/// </list>
/// Comments are respected: a directive inside a <c>/* */</c> block is left as written.
/// </summary>
internal static partial class ShaderPreprocessor
{
    /// <summary>The include every backend generates: Yeti's coordinate-convention helpers.</summary>
    public const string PlatformInclude = "yeti_platform.glsl";

    /// <summary>What a shader's own <c>main</c> is renamed to.</summary>
    public const string UserMain = "yeti_user_main";

    /// <summary>
    /// The define every backend but GL sets in both stages (M22 S4): shaders may write the G-buffer-lite outputs, the
    /// motion vector at location 1 and the surface (normal and roughness) at location 2.
    /// </summary>
    public const string GBufferDefine = "YETI_GBUFFER";

    /// <summary>The colour outputs a G-buffer pass has: the scene colour (0), the motion vector (1) and the surface (2).</summary>
    public const int GBufferLocations = 3;

    [GeneratedRegex(@"layout\s*\(\s*location\s*=\s*\d+\s*\)\s*out\b")]
    private static partial Regex LocatedOutputRegex();

    [GeneratedRegex(@"^(?<indent>[ \t]*)out[ \t]+vec4[ \t]+(?<name>\w+)[ \t]*;", RegexOptions.Multiline)]
    private static partial Regex ColourOutputRegex();

    [GeneratedRegex(@"^(?<indent>[ \t]*)in[ \t]+(?<rest>(?:(?:lowp|mediump|highp|flat|smooth|noperspective)[ \t]+)*\w+[ \t]+(?<name>\w+)[ \t]*(?:\[[^\]]*\])?[ \t]*;)",
        RegexOptions.Multiline)]
    private static partial Regex VertexInputRegex();

    [GeneratedRegex(@"\bvoid\s+main\s*\(\s*(?:void\s*)?\)")]
    private static partial Regex MainRegex();

    /// <summary>
    /// Prepares one stage: defines, includes, vertex input locations and the <c>main</c> wrapper (see the class
    /// remarks). <paramref name="resolve"/> returns an include's text, or null for a name it doesn't know.
    /// </summary>
    public static string Prepare(string source, ShaderStage stage, string defines, Func<string, string?> resolve, in GpuConventions conventions)
    {
        ArgumentNullException.ThrowIfNull(source);
        var platform = PlatformSource(conventions);
        var lines = LineDirectives(conventions);
        var stageDefine = stage == ShaderStage.Vertex ? "#define YETI_VERTEX 1\n" : "#define YETI_FRAGMENT 1\n";
        var gbuffer = conventions != GpuConventions.OpenGl;
        if (gbuffer) stageDefine += "#define " + GBufferDefine + " 1\n";
        var text = InjectDefines(source, stageDefine + defines, lines);
        text = ExpandIncludes(text, name => name == PlatformInclude ? platform : resolve(name), lines);
        if (stage == ShaderStage.Vertex) text = AssignLocations(text);
        return WrapMain(text, conventions, gbuffer && stage == ShaderStage.Fragment);
    }

    /// <summary>
    /// Prepares a compute shader (M22, D-076; GLSL <c>#version 450</c>): <c>YETI_COMPUTE</c> and the caller's defines
    /// after the <c>#version</c> line, then the includes, as <see cref="Prepare"/> does. No input locations and no
    /// <c>main</c> wrapper: compute has no clip space to fix up.
    /// </summary>
    public static string PrepareCompute(string source, string defines, Func<string, string?> resolve, in GpuConventions conventions)
    {
        ArgumentNullException.ThrowIfNull(source);
        var platform = PlatformSource(conventions);
        var lines = LineDirectives(conventions);
        var text = InjectDefines(source, "#define YETI_COMPUTE 1\n" + defines, lines);
        return ExpandIncludes(text, name => name == PlatformInclude ? platform : resolve(name), lines);
    }

    /// <summary>
    /// Whether <see cref="Prepare"/> writes <c>#line</c> directives for <paramref name="conventions"/>: on every backend
    /// but GL. GL's text stays exactly what M19 produced (its driver logs already counted the injected lines).
    /// </summary>
    /// <remarks>
    /// The directives use GLSL 330's rule, which glslang follows from <c>#version 330</c>: the line after
    /// <c>#line N S</c> is line N of source string S. The user's source is string 0; each include gets the next
    /// number, in the order it is first expanded (1, 2, ...), and its own lines count from 1.
    /// </remarks>
    public static bool LineDirectives(in GpuConventions conventions) => conventions != GpuConventions.OpenGl;

    /// <summary>
    /// Inserts <paramref name="defines"/> after the <c>#version</c> line (or at the start if there is none). With
    /// <paramref name="lineDirective"/>, a <c>#line</c> follows them so the source's next line keeps its own number.
    /// </summary>
    public static string InjectDefines(string source, string defines, bool lineDirective = false)
    {
        if (defines.Length == 0) return source;
        var v = source.IndexOf("#version", StringComparison.Ordinal);
        if (v < 0) return defines + (lineDirective ? LineAfter(defines, 1, 0) : "") + source;
        var end = source.IndexOf('\n', v);
        if (end < 0) return source + "\n" + defines;
        var head = source[..(end + 1)];
        var line = lineDirective ? LineAfter(defines, head.AsSpan().Count('\n') + 1, 0) : "";
        return head + defines + line + source[(end + 1)..];
    }

    /// <summary>A <c>#line</c> directive that makes the next line number <paramref name="line"/> of source string <paramref name="sourceString"/>, on a line of its own after <paramref name="before"/>.</summary>
    private static string LineAfter(string before, int line, int sourceString) =>
        (before.EndsWith('\n') ? "" : "\n") + "#line " + line.ToString(CultureInfo.InvariantCulture) + " "
        + sourceString.ToString(CultureInfo.InvariantCulture) + "\n";

    /// <summary>
    /// The v1 text of an engine shader that also compiles against shader interface v2 (M23 A6c): every
    /// <c>#ifdef YETI_V2</c> / <c>#ifndef YETI_V2</c> conditional resolved for a v1 compile, keeping its v1 branch and
    /// dropping the directive lines and the v2 branch. A v1 program then gets exactly the text it got before the v2 guards
    /// were added (GL's driver input is pinned to M19's bytes, and the recording device reflects declarations without a
    /// preprocessor). Other conditionals are kept as written. Pure.
    /// </summary>
    /// <exception cref="InvalidDataException">An <c>#elif</c> in a <c>YETI_V2</c> conditional, or one left open.</exception>
    public static string StripV2(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!source.Contains(V2Define, StringComparison.Ordinal)) return source;
        var output = new StringBuilder(source.Length);
        var stack = new List<(bool V2, bool Keep)>();
        var dropping = 0; // v2 conditionals on the stack whose current branch is dropped
        var start = 0;
        while (start < source.Length)
        {
            var end = source.IndexOf('\n', start);
            var next = end < 0 ? source.Length : end + 1;
            var line = source.AsSpan(start, next - start);
            var directive = Directive(line, out var argument);
            switch (directive)
            {
                case "ifdef" or "ifndef" when IsV2(argument):
                    var keep = directive == "ifndef";
                    stack.Add((true, keep));
                    if (!keep) dropping++;
                    break;
                case "if" or "ifdef" or "ifndef":
                    stack.Add((false, true));
                    if (dropping == 0) output.Append(line);
                    break;
                case "else" when stack.Count > 0 && stack[^1].V2:
                    var top = stack[^1];
                    dropping += top.Keep ? 1 : -1;
                    stack[^1] = (true, !top.Keep);
                    break;
                case "elif" when stack.Count > 0 && stack[^1].V2:
                    throw new InvalidDataException("#elif in a YETI_V2 conditional: write #else.");
                case "endif" when stack.Count > 0:
                    var popped = stack[^1];
                    stack.RemoveAt(stack.Count - 1);
                    if (popped.V2)
                    {
                        if (!popped.Keep) dropping--;
                    }
                    else if (dropping == 0) output.Append(line);
                    break;
                default:
                    if (dropping == 0) output.Append(line);
                    break;
            }
            start = next;
        }
        if (stack.Exists(f => f.V2)) throw new InvalidDataException("A YETI_V2 conditional isn't closed.");
        return output.ToString();
    }

    /// <summary>The define shader interface v2 sets (<c>yeti.glsl</c>); <see cref="StripV2"/> resolves conditionals on it.</summary>
    public const string V2Define = "YETI_V2";

    /// <summary>The preprocessor directive of a line (<c>ifdef</c>, <c>endif</c>, ...) and its first argument, or null.</summary>
    private static string? Directive(ReadOnlySpan<char> line, out string argument)
    {
        argument = "";
        var t = line.Trim();
        if (t.Length < 2 || t[0] != '#') return null;
        t = t[1..].TrimStart();
        var nameEnd = 0;
        while (nameEnd < t.Length && char.IsAsciiLetter(t[nameEnd])) nameEnd++;
        var name = t[..nameEnd].ToString();
        var rest = t[nameEnd..].TrimStart();
        var argEnd = 0;
        while (argEnd < rest.Length && (char.IsAsciiLetterOrDigit(rest[argEnd]) || rest[argEnd] == '_')) argEnd++;
        argument = rest[..argEnd].ToString();
        return name;
    }

    private static bool IsV2(string argument) => argument == V2Define;

    /// <summary>
    /// Replaces each <c>#include "name"</c> line that <paramref name="resolve"/> knows with its text, expanded the same
    /// way, the first time the name appears (later ones become empty lines). Only real directive lines count: the
    /// trimmed line starts with <c>#include</c>, and it is outside a <c>/* */</c> block comment. With
    /// <paramref name="lineDirectives"/>, each expanded include starts with <c>#line 1 S</c> (S = its source-string
    /// number, see <see cref="LineDirectives"/>) and is followed by a <c>#line</c> back to the including file's next line;
    /// <c>#line</c> directives already in the source are followed.
    /// </summary>
    public static string ExpandIncludes(string source, Func<string, string?> resolve, bool lineDirectives = false)
    {
        if (!source.Contains("#include", StringComparison.Ordinal)) return source;
        var output = new StringBuilder(source.Length);
        Expand(source, resolve, new HashSet<string>(StringComparer.Ordinal), output, 0, lineDirectives ? new LineState() : null, 0);
        return output.ToString();
    }

    /// <summary>The next source-string number to give an include.</summary>
    private sealed class LineState
    {
        public int NextString = 1;
    }

    private static void Expand(string source, Func<string, string?> resolve, HashSet<string> done, StringBuilder output, int depth,
        LineState? lines, int sourceString)
    {
        if (depth > 16) throw new InvalidDataException("#include nests more than 16 levels deep (an include cycle?).");
        var inBlock = false;
        var pos = 0;
        var lineNo = 1; // the number the compiler gives the current line
        while (pos < source.Length)
        {
            var newline = source.IndexOf('\n', pos);
            var end = newline < 0 ? source.Length : newline;
            var line = source.AsSpan(pos, end - pos);
            var name = inBlock ? null : IncludeOn(line);
            var text = name != null ? resolve(name) : null;
            var next = lineNo + 1;
            if (text == null)
            {
                output.Append(line);
                if (lines != null && !inBlock && LineDirectiveOn(line) is { } set) { next = set.Line; sourceString = set.SourceString ?? sourceString; }
            }
            else if (done.Add(name!))
            {
                if (lines != null)
                {
                    var own = lines.NextString++;
                    output.Append("#line 1 ").Append(own.ToString(CultureInfo.InvariantCulture)).Append('\n');
                    Expand(text, resolve, done, output, depth + 1, lines, own);
                    output.Append(LineAfter(text, lineNo + 1, sourceString).AsSpan()[..^1]); // the include line's own newline follows
                }
                else
                {
                    Expand(text, resolve, done, output, depth + 1, null, 0);
                    if (text.Length > 0 && text[^1] != '\n') output.Append('\n');
                }
            }
            inBlock = EndsInBlockComment(line, inBlock);
            if (newline >= 0) output.Append('\n');
            pos = end + 1;
            lineNo = next;
        }
    }

    /// <summary>The line and optional source-string number a <c>#line N [S]</c> directive line sets, or null.</summary>
    private static (int Line, int? SourceString)? LineDirectiveOn(ReadOnlySpan<char> line)
    {
        var t = line.Trim();
        if (!t.StartsWith("#line", StringComparison.Ordinal) || t.Length == 5 || !char.IsWhiteSpace(t[5])) return null;
        t = t[5..].Trim();
        var comment = t.IndexOf("//", StringComparison.Ordinal);
        if (comment >= 0) t = t[..comment].TrimEnd();
        var space = t.IndexOfAny(' ', '\t');
        var first = space < 0 ? t : t[..space];
        if (!int.TryParse(first, NumberStyles.None, CultureInfo.InvariantCulture, out var n)) return null;
        if (space < 0) return (n, null);
        return int.TryParse(t[space..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var s) ? (n, s) : null;
    }

    /// <summary>The name the directive line <paramref name="line"/> includes (<c>#include "name"</c>, optionally followed by a line comment), or null.</summary>
    private static string? IncludeOn(ReadOnlySpan<char> line)
    {
        var t = line.Trim();
        if (!t.StartsWith("#include", StringComparison.Ordinal)) return null;
        t = t["#include".Length..].TrimStart();
        if (t.Length < 2 || t[0] != '"') return null;
        var close = t[1..].IndexOf('"');
        if (close <= 0) return null;
        var rest = t[(close + 2)..].Trim();
        return rest.IsEmpty || rest.StartsWith("//", StringComparison.Ordinal) ? t.Slice(1, close).ToString() : null;
    }

    /// <summary>Whether a <c>/* */</c> comment is still open after <paramref name="line"/>, given whether one was open before it.</summary>
    private static bool EndsInBlockComment(ReadOnlySpan<char> line, bool inBlock)
    {
        for (var i = 0; i < line.Length - 1; i++)
        {
            if (inBlock)
            {
                if (line[i] == '*' && line[i + 1] == '/') { inBlock = false; i++; }
            }
            else if (line[i] == '/' && line[i + 1] == '/') return false; // the rest is a line comment
            else if (line[i] == '/' && line[i + 1] == '*') { inBlock = true; i++; }
        }
        return inBlock;
    }

    /// <summary>
    /// Gives every vertex input with a known name (<see cref="AttributeLocations.Of"/>) and no layout of its own an
    /// explicit <c>layout(location = N)</c>. Inputs with a layout, or an unknown name, are left as written.
    /// </summary>
    public static string AssignLocations(string vertexSource) => VertexInputRegex().Replace(vertexSource, m =>
    {
        var location = AttributeLocations.Of(m.Groups["name"].Value);
        return location < 0
            ? m.Value
            : $"{m.Groups["indent"].Value}layout(location = {location.ToString(CultureInfo.InvariantCulture)}) in {m.Groups["rest"].Value}";
    });

    /// <summary>
    /// Renames the shader's <c>main</c> to <see cref="UserMain"/> and appends a <c>main</c> that calls it and then
    /// applies the backend's vertex fix-ups (none on GL): <c>gl_Position.y</c> negated with
    /// <see cref="GpuConventions.FlipClipY"/>, then GL's -1..1 depth mapped onto 0..1 with
    /// <see cref="GpuConventions.ClipDepthZeroToOne"/>. A source without <c>void main()</c> is returned unchanged.
    /// </summary>
    public static string WrapMain(string source, in GpuConventions conventions, bool gbufferDefaults = false)
    {
        var renamed = MainRegex().Replace(source, "void " + UserMain + "()");
        if (ReferenceEquals(renamed, source) || renamed == source) return source;
        var fixup = (conventions.FlipClipY ? "\n    gl_Position.y = -gl_Position.y;" : "")
            + (conventions.ClipDepthZeroToOne ? "\n    gl_Position.z = (gl_Position.z + gl_Position.w) * 0.5;" : "");
        if (fixup.Length > 0) fixup = "\n#ifdef YETI_VERTEX" + fixup + "\n#endif";
        var outputs = "";
        if (gbufferDefaults && GBufferDefaults(ref renamed))
        {
            outputs = "layout(location = 1) out vec4 yetiGBufferVelocity;\nlayout(location = 2) out vec4 yetiGBufferSurface;\n";
            fixup += "\n    yetiGBufferVelocity = vec4(0.0);\n    yetiGBufferSurface = vec4(0.0);";
        }
        return renamed + (renamed.EndsWith('\n') ? "" : "\n") + outputs + "void main()\n{\n    " + UserMain + "();" + fixup + "\n}\n";
    }

    /// <summary>
    /// M22 S4: whether a fragment shader gets the G-buffer defaults (see the class remarks): it declares no output
    /// location itself and has exactly one <c>out vec4</c>, which this gives location 0 (so the defaults at 1 and 2
    /// can't take it).
    /// </summary>
    private static bool GBufferDefaults(ref string fragment)
    {
        if (LocatedOutputRegex().IsMatch(fragment)) return false;
        var outputs = ColourOutputRegex().Matches(fragment);
        if (outputs.Count != 1) return false;
        var m = outputs[0];
        var indent = m.Groups["indent"].Value;
        fragment = string.Concat(fragment.AsSpan(0, m.Index), indent, "layout(location = 0) ", fragment.AsSpan(m.Index + indent.Length));
        return true;
    }

    /// <summary>
    /// <c>yeti_platform.glsl</c> for a device's conventions (docs/design/backend-abstraction.md 2.5). Every stage gets
    /// <c>yetiNdcToUv</c> and <c>yetiDepth</c>; the fragment stage also <c>flipFacing</c> (1 while drawing off-screen on a
    /// backend that flips Y there), <c>yetiFragCoord()</c> and <c>yetiFrontFacing()</c>. The GL definitions are exactly the
    /// expressions the engine's shaders used before M19. SDL3 keeps GL's framebuffer layout (D-074), so it gets the same
    /// text: any conventions that flip off-screen Y and keep <c>gl_FragCoord</c>'s origin at the lower left.
    /// </summary>
    /// <remarks>
    /// M23 A6b (D-077 A6 answer 3): with <see cref="GpuConventions.ReverseZ"/> (the native backend's full tier) the text
    /// also defines <c>YETI_V2_TARGET</c>, and <c>yetiDepth</c> decodes the reverse-Z its depth targets hold back into the
    /// standard depth (near 0, far 1) every v1 shader's math expects. The window is drawn like an off-screen target there
    /// (<see cref="GpuConventions.WindowFlipY"/>), which <c>flipFacing</c> already covers; <c>yetiFragCoord</c> keeps its
    /// meaning through <c>yetiFragCoordFlip</c>, a uniform the device fills (the window's rows counted from its bottom, its
    /// depth as standard depth). <c>yetiNdcToUv</c> keeps GL's text: atlases are drawn unflipped on every backend.
    /// </remarks>
    /// <exception cref="NotSupportedException">Conventions with no off-screen Y flip or a top-left <c>gl_FragCoord</c> (no backend has them).</exception>
    public static string PlatformSource(in GpuConventions conventions)
    {
        if (!conventions.OffscreenFlipY || conventions.FragCoordOriginTopLeft)
            throw new NotSupportedException($"No {PlatformInclude} for the conventions {conventions}: only GL's framebuffer layout is supported.");
        var target = conventions.ReverseZ
            ? """
                // YETI_V2_TARGET: the native backend's full tier (M23): reverse-Z depth targets, every camera image top row first.
                #define YETI_V2_TARGET 1

                """
            : "";
        var depth = conventions.ReverseZ ? "1.0 - stored" : "stored";
        // The native backend draws the window like an off-screen target (WindowFlipY): the device fills yetiFragCoordFlip
        // (scale and offset of y: the window's rows counted from its bottom, as on GL; identity off-screen).
        var fragCoord = conventions.WindowFlipY
            ? """
                uniform vec2 yetiFragCoordFlip;
                vec4 yetiFragCoord()
                {
                    return vec4(gl_FragCoord.x, gl_FragCoord.y * yetiFragCoordFlip.x + yetiFragCoordFlip.y, yetiDepth(gl_FragCoord.z), gl_FragCoord.w);
                }
                """
            : """
                vec4 yetiFragCoord()
                {
                    return gl_FragCoord;
                }
                """;
        return $$"""
            // yeti_platform.glsl: the coordinate conventions of the GPU backend this shader runs on, generated by Yeti.
            //     vec2 yetiNdcToUv(vec2 ndc)   normalized device coordinates (-1..1) to the texture coordinates (0..1) of an
            //                                  image the engine rendered (shadow atlases, the scene depth)
            //     float yetiDepth(float d)     a value read from a depth texture the engine rendered, as standard depth (near 0, far 1)
            //     vec4 yetiFragCoord()         fragment stage: gl_FragCoord with the origin at the lower left, on every backend
            //     bool yetiFrontFacing()       fragment stage: gl_FrontFacing, corrected for off-screen passes
            //     uniform int flipFacing       fragment stage: 1 while drawing off-screen where Y is flipped
            #ifndef YETI_PLATFORM_GLSL
            #define YETI_PLATFORM_GLSL
            {{target}}vec2 yetiNdcToUv(vec2 ndc)
            {
                return ndc * 0.5 + 0.5;
            }
            float yetiDepth(float stored)
            {
                return {{depth}};
            }
            #ifdef YETI_FRAGMENT
            uniform int flipFacing;
            {{fragCoord}}
            bool yetiFrontFacing()
            {
                return gl_FrontFacing != (flipFacing != 0);
            }
            #endif
            #endif

            """;
    }
}

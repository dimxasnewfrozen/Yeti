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
///   fix-ups (M20: SDL3's clip depth), empty on GL.</item>
/// </list>
/// Comments are respected: a directive inside a <c>/* */</c> block is left as written.
/// </summary>
internal static partial class ShaderPreprocessor
{
    /// <summary>The include every backend generates: Yeti's coordinate-convention helpers.</summary>
    public const string PlatformInclude = "yeti_platform.glsl";

    /// <summary>What a shader's own <c>main</c> is renamed to.</summary>
    public const string UserMain = "yeti_user_main";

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
        var stageDefine = stage == ShaderStage.Vertex ? "#define YETI_VERTEX 1\n" : "#define YETI_FRAGMENT 1\n";
        var text = InjectDefines(source, stageDefine + defines);
        text = ExpandIncludes(text, name => name == PlatformInclude ? platform : resolve(name));
        if (stage == ShaderStage.Vertex) text = AssignLocations(text);
        return WrapMain(text, conventions);
    }

    /// <summary>Inserts <paramref name="defines"/> after the <c>#version</c> line (or at the start if there is none).</summary>
    public static string InjectDefines(string source, string defines)
    {
        if (defines.Length == 0) return source;
        var v = source.IndexOf("#version", StringComparison.Ordinal);
        if (v < 0) return defines + source;
        var end = source.IndexOf('\n', v);
        return end < 0 ? source + "\n" + defines : source[..(end + 1)] + defines + source[(end + 1)..];
    }

    /// <summary>
    /// Replaces each <c>#include "name"</c> line that <paramref name="resolve"/> knows with its text, expanded the same
    /// way, the first time the name appears (later ones become empty lines). Only real directive lines count: the
    /// trimmed line starts with <c>#include</c>, and it is outside a <c>/* */</c> block comment.
    /// </summary>
    public static string ExpandIncludes(string source, Func<string, string?> resolve)
    {
        if (!source.Contains("#include", StringComparison.Ordinal)) return source;
        var output = new StringBuilder(source.Length);
        Expand(source, resolve, new HashSet<string>(StringComparer.Ordinal), output, 0);
        return output.ToString();
    }

    private static void Expand(string source, Func<string, string?> resolve, HashSet<string> done, StringBuilder output, int depth)
    {
        if (depth > 16) throw new InvalidDataException("#include nests more than 16 levels deep (an include cycle?).");
        var inBlock = false;
        var pos = 0;
        while (pos < source.Length)
        {
            var newline = source.IndexOf('\n', pos);
            var end = newline < 0 ? source.Length : newline;
            var line = source.AsSpan(pos, end - pos);
            var name = inBlock ? null : IncludeOn(line);
            var text = name != null ? resolve(name) : null;
            if (text == null) output.Append(line);
            else if (done.Add(name!))
            {
                Expand(text, resolve, done, output, depth + 1);
                if (text.Length > 0 && text[^1] != '\n') output.Append('\n');
            }
            inBlock = EndsInBlockComment(line, inBlock);
            if (newline >= 0) output.Append('\n');
            pos = end + 1;
        }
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
    /// applies the backend's fix-ups (none on GL). A source without <c>void main()</c> is returned unchanged.
    /// </summary>
    public static string WrapMain(string source, in GpuConventions conventions)
    {
        var renamed = MainRegex().Replace(source, "void " + UserMain + "()");
        if (ReferenceEquals(renamed, source) || renamed == source) return source;
        var fixup = conventions.ClipDepthZeroToOne
            ? "\n#ifdef YETI_VERTEX\n    gl_Position.z = (gl_Position.z + gl_Position.w) * 0.5;\n#endif"
            : "";
        return renamed + (renamed.EndsWith('\n') ? "" : "\n") + "void main()\n{\n    " + UserMain + "();" + fixup + "\n}\n";
    }

    /// <summary>
    /// <c>yeti_platform.glsl</c> for a device's conventions (docs/design/backend-abstraction.md 2.5). Every stage gets
    /// <c>yetiNdcToUv</c>; the fragment stage also <c>flipFacing</c> (1 while drawing off-screen on a backend that
    /// flips Y there), <c>yetiFragCoord()</c> and <c>yetiFrontFacing()</c>. The GL definitions are exactly the
    /// expressions the engine's shaders used before M19.
    /// </summary>
    /// <exception cref="NotSupportedException">Conventions other than OpenGL's (their definitions arrive with M20's backend).</exception>
    public static string PlatformSource(in GpuConventions conventions)
    {
        if (conventions != GpuConventions.OpenGl)
            throw new NotSupportedException($"No {PlatformInclude} for the conventions {conventions} yet (M20).");
        return """
            // yeti_platform.glsl: the coordinate conventions of the GPU backend this shader runs on, generated by Yeti.
            //     vec2 yetiNdcToUv(vec2 ndc)   normalized device coordinates (-1..1) to the texture coordinates (0..1) of an
            //                                  image the engine rendered (shadow atlases, the scene depth)
            //     vec4 yetiFragCoord()         fragment stage: gl_FragCoord with the origin at the lower left, on every backend
            //     bool yetiFrontFacing()       fragment stage: gl_FrontFacing, corrected for off-screen passes
            //     uniform int flipFacing       fragment stage: 1 while drawing off-screen where Y is flipped
            #ifndef YETI_PLATFORM_GLSL
            #define YETI_PLATFORM_GLSL
            vec2 yetiNdcToUv(vec2 ndc)
            {
                return ndc * 0.5 + 0.5;
            }
            #ifdef YETI_FRAGMENT
            uniform int flipFacing;
            vec4 yetiFragCoord()
            {
                return gl_FragCoord;
            }
            bool yetiFrontFacing()
            {
                return gl_FrontFacing != (flipFacing != 0);
            }
            #endif
            #endif

            """;
    }
}

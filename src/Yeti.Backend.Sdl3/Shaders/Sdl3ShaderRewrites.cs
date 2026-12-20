using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Yeti.Backend.Sdl3;

/// <summary>
/// The SDL3-only rewrites of a stage's preprocessed GLSL (<see cref="ShaderPreprocessor.Prepare"/> output), before
/// glslang sees it (docs/design/sdl3-backend.md 3.1, 2.6 #5, 2.5):
/// <list type="bullet">
///   <item><b>Bone indices</b> (vertex): <c>layout(location = N) in vec4 vertexBoneIndices;</c> (or <c>vertexBoneIds</c>)
///   becomes a <c>uvec4</c> input plus a widening <c>#define</c>, so a <c>UByte4</c>/<c>UShort4</c> stream (Vulkan's
///   uint formats) feeds it unchanged.</item>
///   <item><b>Sampler arrays</b>: <c>uniform sampler2D faces[6];</c> becomes <c>faces_0 .. faces_5</c> and constant
///   indices <c>faces[3]</c> become <c>faces_3</c>. SDL binds one descriptor per binding, so arrays can't be bound. A
///   non-constant index is an error.</item>
///   <item><b><c>gl_PointSize</c></b> (vertex): the wrapper <c>main</c> writes 1.0 before the user's <c>main</c> runs,
///   so a point-list pipeline has a defined size (GL's default) unless the shader sets its own.</item>
/// </list>
/// Each rewrite keeps every user line at its own number: a line it adds is followed by a <c>#line</c> back.
/// </summary>
internal static partial class Sdl3ShaderRewrites
{
    /// <summary>The prefix of the <c>uvec4</c> input that replaces a bone-index input.</summary>
    public const string UintInputPrefix = "yeti_";

    /// <summary>The suffix of the <c>uvec4</c> input that replaces a bone-index input.</summary>
    public const string UintInputSuffix = "_u";

    [GeneratedRegex(@"^(?<indent>[ \t]*)layout\s*\(\s*location\s*=\s*(?<loc>\d+)\s*\)\s*in\s+vec4\s+(?<name>vertexBoneIndices|vertexBoneIds)\s*;(?<rest>[^\n]*)$",
        RegexOptions.Multiline)]
    private static partial Regex BoneInputRegex();

    [GeneratedRegex(@"^(?<indent>[ \t]*)uniform\s+(?:(?:lowp|mediump|highp)\s+)?(?<type>\w*sampler\w*)\s+(?<name>\w+)\s*\[\s*(?<size>\w+)\s*\]\s*;(?<rest>[^\n]*)$",
        RegexOptions.Multiline)]
    private static partial Regex SamplerArrayRegex();

    [GeneratedRegex(@"^\s*#\s*define\s+(\w+)\s+(\d+)\s*$", RegexOptions.Multiline)]
    private static partial Regex DefineRegex();

    /// <summary>
    /// The input name a reflected vertex input stands for: <c>yeti_vertexBoneIndices_u</c> is
    /// <c>vertexBoneIndices</c>; any other name is itself.
    /// </summary>
    public static string InputName(string spirvName) =>
        spirvName.StartsWith(UintInputPrefix, StringComparison.Ordinal) && spirvName.EndsWith(UintInputSuffix, StringComparison.Ordinal)
            && spirvName.Length > UintInputPrefix.Length + UintInputSuffix.Length
            ? spirvName[UintInputPrefix.Length..^UintInputSuffix.Length]
            : spirvName;

    /// <summary>
    /// Applies the rewrites for one stage. <paramref name="samplerArrays"/> receives each split array (name, element
    /// count). Null and an <paramref name="error"/> when a sampler array is indexed with something other than an
    /// integer literal in range.
    /// </summary>
    public static string? Apply(string source, ShaderStage stage, List<(string Name, int Count)> samplerArrays, out string error)
    {
        error = "";
        var text = SplitSamplerArrays(source, samplerArrays, out error);
        if (text == null) return null;
        if (stage == ShaderStage.Vertex)
        {
            text = WidenBoneIndices(text);
            text = WritePointSize(text);
        }
        return text;
    }

    /// <summary>Turns a <c>vec4</c> bone-index input into a <c>uvec4</c> one with a widening macro of the old name.</summary>
    public static string WidenBoneIndices(string source)
    {
        var m = BoneInputRegex().Match(source);
        if (!m.Success) return source;
        var name = m.Groups["name"].Value;
        var uintName = UintInputPrefix + name + UintInputSuffix;
        var (line, sourceString) = LogicalLine(source, m.Index);
        var replacement = $"{m.Groups["indent"].Value}layout(location = {m.Groups["loc"].Value}) in uvec4 {uintName};{m.Groups["rest"].Value}\n"
            + $"#define {name} vec4({uintName})\n"
            + LineDirective(line + 1, sourceString);
        return source[..m.Index] + replacement + source[(m.Index + m.Length)..];
    }

    /// <summary>
    /// Adds <c>gl_PointSize = 1.0;</c> to the vertex wrapper's <c>main</c>, before the user's <c>main</c> is called,
    /// unless the source mentions <c>gl_PointSize</c> or redeclares <c>gl_PerVertex</c> itself.
    /// </summary>
    public static string WritePointSize(string source)
    {
        if (source.Contains("gl_PointSize", StringComparison.Ordinal) || source.Contains("gl_PerVertex", StringComparison.Ordinal)) return source;
        const string call = "\n{\n    " + ShaderPreprocessor.UserMain + "();";
        var at = source.LastIndexOf("void main()" + call, StringComparison.Ordinal);
        if (at < 0) return source;
        var insert = at + "void main()\n{\n".Length;
        return source[..insert] + "    gl_PointSize = 1.0;\n" + source[insert..];
    }

    /// <summary>
    /// Splits each <c>uniform samplerX name[N];</c> (N a literal or a <c>#define</c>d number) into N samplers
    /// <c>name_0 .. name_{N-1}</c> declared on the same line, and rewrites <c>name[k]</c> (k a literal) to
    /// <c>name_k</c>. Null with <paramref name="error"/> for any other use of <c>name[...]</c>.
    /// </summary>
    public static string? SplitSamplerArrays(string source, List<(string Name, int Count)> arrays, out string error)
    {
        error = "";
        if (!source.Contains("sampler", StringComparison.Ordinal)) return source;
        // Matched on a copy with comments blanked (same length, so positions carry over): a commented-out declaration or
        // index isn't rewritten or rejected.
        var code = BlankComments(source);
        var matches = SamplerArrayRegex().Matches(code);
        if (matches.Count == 0) return source;

        var defines = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (Match d in DefineRegex().Matches(code))
            defines[d.Groups[1].Value] = int.Parse(d.Groups[2].Value, CultureInfo.InvariantCulture);

        var text = new StringBuilder(source.Length + 64);
        var pos = 0;
        var split = new List<(string Name, int Count)>();
        foreach (Match m in matches)
        {
            var name = m.Groups["name"].Value;
            var size = m.Groups["size"].Value;
            if (!int.TryParse(size, NumberStyles.None, CultureInfo.InvariantCulture, out var count) && !defines.TryGetValue(size, out count))
            {
                error = $"The sampler array '{name}[{size}]' needs a size the SDL3 backend can read: an integer or a #define'd integer.";
                return null;
            }
            if (count < 1)
            {
                error = $"The sampler array '{name}' has {count} elements.";
                return null;
            }
            text.Append(source, pos, m.Index - pos);
            text.Append(m.Groups["indent"].Value).Append("uniform ").Append(m.Groups["type"].Value).Append(' ');
            for (var i = 0; i < count; i++)
                text.Append(i == 0 ? "" : ", ").Append(name).Append('_').Append(i.ToString(CultureInfo.InvariantCulture));
            var rest = m.Groups["rest"];
            text.Append(';').Append(source, rest.Index, rest.Length); // from the source: a trailing comment stays as written
            pos = m.Index + m.Length;
            split.Add((name, count));
        }
        text.Append(source, pos, source.Length - pos);
        var result = text.ToString();

        foreach (var (name, count) in split)
        {
            var index = new Regex(@"\b" + Regex.Escape(name) + @"\s*\[\s*(?<k>[^\]]*?)\s*\]", RegexOptions.CultureInvariant);
            string? bad = null;
            var resultCode = BlankComments(result);
            result = index.Replace(result, im =>
            {
                if (resultCode[im.Index] == ' ' && !char.IsWhiteSpace(result[im.Index])) return im.Value; // inside a comment
                var k = im.Groups["k"].Value;
                if (int.TryParse(k, NumberStyles.None, CultureInfo.InvariantCulture, out var i) && i < count)
                    return name + "_" + i.ToString(CultureInfo.InvariantCulture);
                bad ??= k;
                return im.Value;
            });
            if (bad != null)
            {
                error = $"The sampler array '{name}' is indexed with '{bad}'. The SDL3 backend binds each element of a sampler array to its own "
                    + $"slot, so index it with an integer literal from 0 to {count - 1} (for example '{name}[0]').";
                return null;
            }
            arrays.Add((name, count));
        }
        return result;
    }

    /// <summary>
    /// <paramref name="source"/> with every <c>//</c> and <c>/* */</c> comment's characters replaced by spaces (newlines
    /// kept), so offsets in it are offsets in the source.
    /// </summary>
    internal static string BlankComments(string source)
    {
        var chars = source.ToCharArray();
        for (var i = 0; i < chars.Length - 1; i++)
        {
            if (chars[i] != '/') continue;
            if (chars[i + 1] == '/')
            {
                for (; i < chars.Length && chars[i] != '\n'; i++) chars[i] = ' ';
            }
            else if (chars[i + 1] == '*')
            {
                var end = source.IndexOf("*/", i + 2, StringComparison.Ordinal);
                end = end < 0 ? chars.Length : end + 2;
                for (; i < end; i++)
                    if (chars[i] != '\n') chars[i] = ' ';
                i--;
            }
        }
        return new string(chars);
    }

    /// <summary>
    /// The (line, source string) a GLSL 330 compiler gives the line containing <paramref name="index"/>, following
    /// <c>#line N [S]</c> directives (the line after one is line N of string S).
    /// </summary>
    public static (int Line, int SourceString) LogicalLine(string text, int index)
    {
        var (line, sourceString) = (1, 0);
        var pos = 0;
        while (pos < text.Length)
        {
            var newline = text.IndexOf('\n', pos);
            var end = newline < 0 ? text.Length : newline;
            if (index <= end) return (line, sourceString);
            var t = text.AsSpan(pos, end - pos).Trim();
            if (t.StartsWith("#line ", StringComparison.Ordinal) && Directive(t[6..]) is { } set)
            {
                line = set.Line;
                sourceString = set.SourceString ?? sourceString;
            }
            else line++;
            if (newline < 0) break;
            pos = newline + 1;
        }
        return (line, sourceString);
    }

    private static (int Line, int? SourceString)? Directive(ReadOnlySpan<char> args)
    {
        args = args.Trim();
        var space = args.IndexOfAny(' ', '\t');
        var first = space < 0 ? args : args[..space];
        if (!int.TryParse(first, NumberStyles.None, CultureInfo.InvariantCulture, out var n)) return null;
        if (space < 0) return (n, null);
        return int.TryParse(args[space..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var s) ? (n, s) : (n, null);
    }

    private static string LineDirective(int line, int sourceString) =>
        "#line " + line.ToString(CultureInfo.InvariantCulture) + " " + sourceString.ToString(CultureInfo.InvariantCulture);
}

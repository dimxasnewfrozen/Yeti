using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Yeti.Scenes;

/// <summary>
/// The one-line value layout of scene and data asset files: <c>{ "a": 1, "b": [1, 2] }</c>, with <c>{}</c> and
/// <c>[]</c> for empty ones. Every writer formats values through it, so the same data always gives the same bytes,
/// whoever wrote the file (diff-friendly).
/// </summary>
internal static class JsonLayout
{
    /// <summary>Options for writers whose output goes through <see cref="OneLine(ReadOnlySpan{byte})"/>.</summary>
    public static readonly JsonWriterOptions Compact = new()
    {
        Indented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, // keep non-ASCII text readable
        SkipValidation = false,
    };

    /// <summary>Options for the file-level structure (objects and arrays that span lines).</summary>
    public static readonly JsonWriterOptions Indented = new()
    {
        Indented = true,
        NewLine = "\n", // the same bytes on every OS, for clean diffs
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Reformats JSON text (compact or not) as one canonical line. Whitespace outside strings is replaced.</summary>
    public static string OneLine(ReadOnlySpan<byte> utf8) => OneLine(Encoding.UTF8.GetString(utf8));

    /// <summary>Reformats JSON text (compact or not) as one canonical line. Whitespace outside strings is replaced.</summary>
    public static string OneLine(string json)
    {
        var sb = new StringBuilder(json.Length + json.Length / 4);
        var inString = false;
        for (var i = 0; i < json.Length; i++)
        {
            var c = json[i];
            if (inString)
            {
                sb.Append(c);
                if (c == '\\' && i + 1 < json.Length) sb.Append(json[++i]);
                else if (c == '"') inString = false;
                continue;
            }
            switch (c)
            {
                case ' ' or '\t' or '\r' or '\n':
                    break;
                case '"':
                    inString = true;
                    sb.Append(c);
                    break;
                case ':':
                    sb.Append(": ");
                    break;
                case ',':
                    sb.Append(", ");
                    break;
                case '{':
                    sb.Append(NextNonSpace(json, i + 1) == '}' ? "{" : "{ ");
                    break;
                case '}':
                    if (sb.Length > 0 && sb[^1] != '{') sb.Append(' ');
                    sb.Append('}');
                    break;
                default:
                    sb.Append(c);
                    break;
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// A component's one-line value as scene files lay it out: unchanged, except that <see cref="SceneOverrides"/> takes a
    /// line per override, so a change to one shows as one changed line.
    /// </summary>
    public static string Component(string name, string oneLine)
    {
        if (name != "yeti.scene-overrides" || JsonNode.Parse(oneLine)?["Items"] is not JsonArray { Count: > 0 } items) return oneLine;
        const string indent = "        "; // where a component's name starts
        var sb = new StringBuilder("{ \"Items\": [\n");
        for (var i = 0; i < items.Count; i++)
            sb.Append(indent).Append("  ").Append(OneLine(items[i])).Append(i < items.Count - 1 ? ",\n" : "\n");
        return sb.Append(indent).Append("] }").ToString();
    }

    private static char NextNonSpace(string s, int i)
    {
        while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
        return i < s.Length ? s[i] : '\0';
    }

    /// <summary>A node as one canonical line.</summary>
    public static string OneLine(JsonNode? node) =>
        node == null ? "null" : OneLine(node.ToJsonString(NodeOptions));

    private static readonly JsonSerializerOptions NodeOptions = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}

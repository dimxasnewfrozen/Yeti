using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Yeti.EditorApp;

/// <summary>Changes one property of a JSON file's text and leaves the rest, comments included, as it was written.</summary>
internal static class JsonText
{
    private static readonly JsonSerializerOptions Plain = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>A property of the root object: where its name starts, and its value.</summary>
    private readonly record struct Property(string Name, int Start, int ValueStart, int End);

    /// <summary>Sets a property of the root object, adding it at the end if it isn't there; null removes it.</summary>
    public static string Set(string json, string name, JsonNode? value)
    {
        var properties = Read(json, out var close);
        var at = properties.FindIndex(p => p.Name == name);
        var newline = json.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var indent = properties.Count > 0 ? IndentAt(json, properties[0].Start) : "  ";
        if (value == null) return at < 0 ? json : Remove(json, properties, at);
        var text = Format(value, indent, newline);
        if (at >= 0) return json[..properties[at].ValueStart] + text + json[properties[at].End..];
        var added = newline + indent + JsonSerializer.Serialize(name, Plain) + ": " + text;
        if (properties.Count == 0) return json[..close].TrimEnd() + added + newline + json[close..];

        // After the last property. Its comma goes right behind it, and a comment on its line stays there.
        var end = properties[^1].End;
        var comma = Comma(json, end, close);
        if (comma < 0)
        {
            json = json.Insert(end, ",");
            comma = end;
            close++;
        }
        else added += ","; // a file with a trailing comma keeps one
        var line = json.IndexOf('\n', comma) is >= 0 and var n && n < close ? n : close;
        var rest = json[(comma + 1)..line].Trim();
        if (rest.Length > 0 && !rest.StartsWith("//", StringComparison.Ordinal) && !rest.StartsWith("/*", StringComparison.Ordinal)) line = comma + 1;
        while (line > comma + 1 && char.IsWhiteSpace(json[line - 1])) line--;
        // { "a": 1 }: the brace goes on a line of its own.
        return json[line..close].Contains('\n') ? json.Insert(line, added) : json[..line] + added + newline + json[close..];
    }

    /// <summary>JSON laid out to be read: objects over several lines, but short ones, and arrays of plain values, on one.</summary>
    public static string Format(JsonNode? value, string indent, string newline)
    {
        switch (value)
        {
            case JsonObject o:
            {
                if (o.Count == 0) return "{}";
                if (o.Count <= 2 && o.All(static p => p.Value is null or JsonValue))
                    return "{ " + string.Join(", ", o.Select(p => Name(p.Key) + Format(p.Value, "", newline))) + " }";
                var inner = indent + "  ";
                return "{" + newline + string.Join("," + newline, o.Select(p => inner + Name(p.Key) + Format(p.Value, inner, newline))) + newline + indent + "}";
            }
            case JsonArray a:
            {
                if (a.All(static v => v is null or JsonValue)) return "[" + string.Join(", ", a.Select(v => Format(v, "", newline))) + "]";
                var inner = indent + "  ";
                return "[" + newline + string.Join("," + newline, a.Select(v => inner + Format(v, inner, newline))) + newline + indent + "]";
            }
            default:
                return value?.ToJsonString(Plain) ?? "null";
        }

        static string Name(string key) => JsonSerializer.Serialize(key, Plain) + ": ";
    }

    private static string Remove(string json, List<Property> properties, int at)
    {
        var (start, end) = (properties[at].Start, properties[at].End);
        var after = Comma(json, end, at + 1 < properties.Count ? properties[at + 1].Start : json.Length);
        if (after >= 0) end = after + 1;
        (start, end) = ProjectFileText.WholeLines(json, start, end);
        json = json.Remove(start, end - start);
        if (after < 0 && at > 0 && Comma(json, properties[at - 1].End, start) is >= 0 and var before) json = json.Remove(before, 1); // it was the last one
        return json;
    }

    /// <summary>The next comma, past white space and comments; -1 if something else comes first.</summary>
    private static int Comma(string json, int from, int to)
    {
        for (var i = from; i < to; i++)
        {
            if (json[i] == ',') return i;
            if (char.IsWhiteSpace(json[i])) continue;
            if (json.AsSpan(i).StartsWith("//")) i = json.IndexOf('\n', i) is >= 0 and var n ? n : to;
            else if (json.AsSpan(i).StartsWith("/*")) i = json.IndexOf("*/", i, StringComparison.Ordinal) is >= 0 and var e ? e + 1 : to;
            else return -1;
        }
        return -1;
    }

    private static string IndentAt(string json, int at)
    {
        var indent = json[(json.LastIndexOf('\n', at) + 1)..at];
        return string.IsNullOrWhiteSpace(indent) ? indent : "  ";
    }

    private static List<Property> Read(string json, out int close)
    {
        var utf8 = Encoding.UTF8.GetBytes(json);
        var reader = new Utf8JsonReader(utf8, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var properties = new List<Property>();
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) throw new InvalidDataException("It isn't a JSON object.");
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var name = reader.GetString()!;
            var start = reader.TokenStartIndex;
            reader.Read();
            var value = reader.TokenStartIndex;
            reader.Skip();
            properties.Add(new Property(name, Index(start), Index(value), Index(reader.BytesConsumed)));
        }
        close = Index(reader.TokenStartIndex);
        return properties;

        int Index(long bytes) => Encoding.UTF8.GetCharCount(utf8, 0, (int)bytes);
    }
}

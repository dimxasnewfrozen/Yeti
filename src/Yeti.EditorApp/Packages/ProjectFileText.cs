using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Yeti.EditorApp;

/// <summary>
/// Adds and removes package references in the text of a <c>.csproj</c>. Only the reference's own line changes, so the
/// formatting and comments stay.
/// </summary>
internal static partial class ProjectFileText
{
    /// <summary>One <c>YetiReference</c>, <c>PackageReference</c> or <c>ProjectReference</c>.</summary>
    /// <param name="Package">The package's name; for a project reference, the project's.</param>
    /// <param name="Item">The element's name.</param>
    /// <param name="Include">The package's or project's part of the attribute, unescaped.</param>
    /// <param name="Version">A package reference's version, or null.</param>
    /// <param name="Condition">On the reference or its group, or null.</param>
    /// <param name="Start">Where the element starts in the text.</param>
    /// <param name="End">Just past its end.</param>
    public sealed record Reference(string Package, string Item, string Include, string? Version, string? Condition, int Start, int End);

    /// <summary>The references in a project's text, in order. An item that lists several packages gives one each.</summary>
    /// <exception cref="InvalidDataException">The text isn't well-formed XML.</exception>
    public static List<Reference> References(string xml)
    {
        XDocument doc;
        try { doc = XDocument.Parse(xml, LoadOptions.SetLineInfo); }
        catch (XmlException e) { throw new InvalidDataException("not valid XML: " + e.Message, e); }
        var lines = LineStarts(xml);
        var found = new List<Reference>();
        foreach (var item in doc.Descendants())
        {
            var kind = item.Name.LocalName;
            if (kind is not ("YetiReference" or "PackageReference" or "ProjectReference") || item.Attribute("Include") is not { } include) continue;
            var info = (IXmlLineInfo)item;
            var start = lines[info.LineNumber - 1] + info.LinePosition - 2; // the position is the name's, after '<'
            var condition = item.Attribute("Condition")?.Value ?? item.Parent?.Attribute("Condition")?.Value;
            foreach (var one in include.Value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var name = kind == "ProjectReference" ? Path.GetFileNameWithoutExtension(one.Replace('\\', '/')) : one;
                found.Add(new Reference(name, kind, one, item.Attribute("Version")?.Value, condition, start, ElementEnd(xml, start, kind)));
            }
        }
        return found;
    }

    /// <summary>
    /// Adds a reference to <paramref name="package"/> after the last one like it (or in a group of its own), written as
    /// <paramref name="like"/> is.
    /// </summary>
    /// <param name="xml">The project's text.</param>
    /// <param name="package">The package's name.</param>
    /// <param name="like">A reference to another Yeti package, whose style is followed.</param>
    /// <param name="likeFolder">The folder of the project <paramref name="like"/> is in.</param>
    /// <param name="folder">This project's folder.</param>
    /// <param name="condition">A condition for the reference, or null.</param>
    public static string Add(string xml, string package, Reference like, string likeFolder, string folder, string? condition)
    {
        var newline = xml.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var element = $"<{like.Item} Include=\"{Escape(IncludeFor(package, like, likeFolder, folder))}\""
                      + (like is { Item: "PackageReference", Version: { } version } ? $" Version=\"{Escape(version)}\"" : "")
                      + (condition != null ? $" Condition=\"{Escape(condition)}\"" : "") + " />";

        var here = References(xml);
        var after = here.FindLast(r => r.Item == like.Item && r.Condition == condition) ?? here.FindLast(static r => r.Condition == null);
        if (after != null)
        {
            var line = xml.LastIndexOf('\n', Math.Max(0, after.Start - 1)) + 1;
            var indent = xml[line..after.Start];
            if (!string.IsNullOrWhiteSpace(indent)) indent = "    ";
            // A comment at the end of the line belongs to the reference before.
            var end = after.End;
            var lineEnd = xml.IndexOf('\n', end) is >= 0 and var n ? n : xml.Length;
            var rest = xml[end..lineEnd].TrimEnd();
            if (rest.TrimStart().StartsWith("<!--", StringComparison.Ordinal) && rest.EndsWith("-->", StringComparison.Ordinal)) end += rest.Length;
            return xml.Insert(end, newline + indent + element);
        }
        var group = $"  <ItemGroup>{newline}    {element}{newline}  </ItemGroup>{newline}";
        var close = xml.LastIndexOf("</Project>", StringComparison.Ordinal);
        if (close >= 0) return xml.Insert(close, (close > 0 && xml[close - 1] != '\n' ? newline : "") + group);
        var empty = EmptyProject().Match(xml); // <Project Sdk="..." />
        return empty.Success
            ? xml[..empty.Index] + $"<Project{empty.Groups["attributes"].Value.TrimEnd()}>{newline}{group}</Project>" + xml[(empty.Index + empty.Length)..]
            : throw new InvalidDataException("it has no </Project>.");
    }

    /// <summary>Removes the references to <paramref name="package"/>, with their lines, and an item group that this leaves empty.</summary>
    public static string Remove(string xml, string package)
    {
        while (References(xml).Find(r => r.Package.Equals(package, StringComparison.OrdinalIgnoreCase)) is { } found)
        {
            var text = xml[found.Start..found.End];
            var value = IncludeAttribute().Match(text).Groups["value"];
            var others = value.Value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(n => n != Escape(found.Include)).ToArray();
            if (others.Length > 0)
            {
                xml = xml[..found.Start] + text[..value.Index] + string.Join(';', others) + text[(value.Index + value.Length)..] + xml[found.End..];
                continue;
            }
            var (start, end) = WholeLines(xml, found.Start, found.End);
            xml = xml.Remove(start, end - start);
            foreach (Match group in EmptyGroup().Matches(xml))
            {
                if (start < group.Index || start > group.Index + group.Length) continue;
                xml = xml.Remove(group.Index, group.Length);
                break;
            }
        }
        return xml;
    }

    /// <summary>A range of the text, widened to its whole lines when nothing else is on them.</summary>
    internal static (int Start, int End) WholeLines(string text, int start, int end)
    {
        var line = start == 0 ? 0 : text.LastIndexOf('\n', start - 1) + 1;
        var next = text.IndexOf('\n', end) is >= 0 and var n ? n + 1 : text.Length;
        return string.IsNullOrWhiteSpace(text[line..start]) && string.IsNullOrWhiteSpace(text[end..next]) ? (line, next) : (start, end);
    }

    private static string IncludeFor(string package, Reference like, string likeFolder, string folder)
    {
        if (like.Item != "ProjectReference") return package;
        var path = like.Include.Replace(like.Package, package, StringComparison.Ordinal); // ../src/Yeti.Core/Yeti.Core.csproj
        if (likeFolder == folder || path.Contains("$(", StringComparison.Ordinal) || Path.IsPathRooted(path)) return path;
        return Path.GetRelativePath(folder, Path.GetFullPath(path.Replace('\\', '/'), likeFolder)).Replace('\\', '/');
    }

    /// <summary>Just past the element that starts at <paramref name="start"/>: its <c>/&gt;</c>, or its closing tag.</summary>
    private static int ElementEnd(string xml, int start, string name)
    {
        var quote = '\0';
        for (var i = start; i < xml.Length; i++)
        {
            if (quote != 0)
            {
                if (xml[i] == quote) quote = '\0';
            }
            else if (xml[i] is '"' or '\'') quote = xml[i];
            else if (xml[i] == '>')
            {
                if (xml[i - 1] == '/') return i + 1;
                var close = xml.IndexOf("</" + name, i, StringComparison.Ordinal);
                return close < 0 ? i + 1 : xml.IndexOf('>', close) + 1;
            }
        }
        return xml.Length;
    }

    private static List<int> LineStarts(string text)
    {
        var starts = new List<int> { 0 };
        for (var i = 0; i < text.Length; i++)
            if (text[i] == '\n' || (text[i] == '\r' && (i + 1 == text.Length || text[i + 1] != '\n'))) starts.Add(i + 1);
        return starts;
    }

    private static string Escape(string value) => value.Replace("&", "&amp;").Replace("<", "&lt;").Replace("\"", "&quot;");

    [GeneratedRegex(@"[ \t]*<ItemGroup[^>]*>\s*</ItemGroup>[ \t]*(\r?\n)?")]
    private static partial Regex EmptyGroup();

    [GeneratedRegex(@"<Project(?<attributes>(\s[^>]*?)?)/>")]
    private static partial Regex EmptyProject();

    [GeneratedRegex("""\bInclude\s*=\s*(?<q>["'])(?<value>.*?)\k<q>""")]
    private static partial Regex IncludeAttribute();
}

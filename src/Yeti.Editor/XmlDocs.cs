using System.Reflection;
using System.Text;
using System.Xml;

namespace Yeti.Editor;

/// <summary>
/// The XML documentation summaries of types, fields and properties as plain text, for the inspector's help. Each assembly's
/// <c>.xml</c> file is read once, when something in it is first asked for; without the file there is no text.
/// </summary>
internal static class XmlDocs
{
    private static readonly Dictionary<Assembly, Dictionary<string, string>> Files = [];
    private static readonly List<string> Folders = [];

    /// <summary>Also looks in <paramref name="folder"/>: where a game's assemblies were read from (they are loaded from memory, so they don't know).</summary>
    public static void AddFolder(string folder)
    {
        lock (Files)
            if (!Folders.Contains(folder)) Folders.Add(folder);
    }

    /// <summary>The summary of a type, a field (an enum value is one too) or a property, or null.</summary>
    public static string? Summary(MemberInfo member)
    {
        var type = member as Type ?? member.DeclaringType;
        if (type == null) return null;
        if (type.IsConstructedGenericType) type = type.GetGenericTypeDefinition();
        var name = type.FullName?.Replace('+', '.');
        if (name == null) return null;
        var key = member is Type ? "T:" + name : (member is PropertyInfo ? "P:" : "F:") + name + "." + member.Name;
        lock (Files)
        {
            if (!Files.TryGetValue(type.Assembly, out var docs)) Files[type.Assembly] = docs = Find(type.Assembly) is { } path ? Read(path) : [];
            return docs.GetValueOrDefault(key);
        }
    }

    private static string? Find(Assembly assembly)
    {
        var name = assembly.GetName().Name;
        if (string.IsNullOrEmpty(name)) return null;
        List<string> candidates = [];
        if (!string.IsNullOrEmpty(assembly.Location)) candidates.Add(Path.ChangeExtension(assembly.Location, ".xml"));
        candidates.Add(Path.Combine(AppContext.BaseDirectory, name + ".xml"));
        foreach (var folder in Folders) candidates.Add(Path.Combine(folder, name + ".xml"));
        // A package's file isn't copied to the game's output: read it where NuGet keeps it.
        if (assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion is { } version)
        {
            var packages = Environment.GetEnvironmentVariable("NUGET_PACKAGES");
            if (string.IsNullOrEmpty(packages))
                packages = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
            var package = Path.Combine(packages, name.ToLowerInvariant(), version.Split('+')[0].ToLowerInvariant(), "lib");
            if (Directory.Exists(package))
                foreach (var framework in Directory.EnumerateDirectories(package)) candidates.Add(Path.Combine(framework, name + ".xml"));
        }
        return candidates.Find(File.Exists);
    }

    /// <summary>The types', fields' and properties' summaries in a documentation file; what was read before an error if it is damaged.</summary>
    internal static Dictionary<string, string> Read(string path)
    {
        var docs = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            using var reader = XmlReader.Create(path, new XmlReaderSettings { IgnoreComments = true, DtdProcessing = DtdProcessing.Prohibit });
            string? member = null;
            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element) continue;
                if (reader.Name == "member") member = reader.GetAttribute("name");
                else if (reader.Name == "summary" && member != null && member.Length > 2 && member[0] is 'T' or 'F' or 'P')
                {
                    using var summary = reader.ReadSubtree();
                    var text = Plain(summary);
                    if (text.Length > 0) docs[member!] = text;
                }
            }
        }
        catch (Exception e) when (e is IOException or XmlException or UnauthorizedAccessException) { }
        return docs;
    }

    /// <summary>The text of a summary: references as their short names, white space collapsed, a line per paragraph.</summary>
    private static string Plain(XmlReader reader)
    {
        var text = new StringBuilder();
        while (reader.Read())
        {
            switch (reader.NodeType)
            {
                case XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.SignificantWhitespace or XmlNodeType.Whitespace:
                    foreach (var c in reader.Value)
                    {
                        if (!char.IsWhiteSpace(c)) text.Append(c);
                        else if (text.Length > 0 && !char.IsWhiteSpace(text[^1])) text.Append(' ');
                    }
                    break;
                case XmlNodeType.Element when reader.Name is "para" or "item" or "br" && text.Length > 0:
                    while (text.Length > 0 && text[^1] == ' ') text.Length--;
                    if (text.Length > 0 && text[^1] != '\n') text.Append('\n');
                    break;
                case XmlNodeType.Element when reader.IsEmptyElement:
                    text.Append(reader.GetAttribute("langword") ?? reader.GetAttribute("name") ?? ShortName(reader.GetAttribute("cref") ?? reader.GetAttribute("href") ?? ""));
                    break;
            }
        }
        return text.ToString().Trim();
    }

    /// <summary>"Shadows" for "P:Yeti.Graphics.Lighting.Shadows"; a method without its parameters.</summary>
    private static string ShortName(string reference)
    {
        if (reference.Contains("://", StringComparison.Ordinal)) return reference;
        var end = reference.IndexOf('(');
        if (end >= 0) reference = reference[..end];
        reference = reference[(reference.LastIndexOfAny(['.', ':']) + 1)..];
        var generic = reference.IndexOf('`');
        return generic >= 0 ? reference[..generic] : reference;
    }
}

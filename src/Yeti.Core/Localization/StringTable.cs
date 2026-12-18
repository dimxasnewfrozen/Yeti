using System.Text.Json;
using Yeti.Assets;

namespace Yeti.Localization;

/// <summary>
/// One localized string: plain text, or plural forms by <see cref="PluralCategory"/>. Values keep any inline markup or
/// placeholders (<c>{0}</c>, <c>{name}</c>) as written; <see cref="Localizer"/> formats them.
/// </summary>
public sealed class LocalizedString
{
    private readonly string?[] _forms = new string?[6];

    /// <summary>A plain (non-plural) string.</summary>
    public LocalizedString(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        _forms[(int)PluralCategory.Other] = text;
    }

    /// <summary>A plural string; <paramref name="forms"/> should include <see cref="PluralCategory.Other"/>.</summary>
    /// <exception cref="ArgumentException">No form is given.</exception>
    public LocalizedString(IReadOnlyDictionary<PluralCategory, string> forms)
    {
        ArgumentNullException.ThrowIfNull(forms);
        if (forms.Count == 0) throw new ArgumentException("A plural string needs at least one form.", nameof(forms));
        foreach (var (category, text) in forms) _forms[(int)category] = text;
        IsPlural = true;
    }

    /// <summary>Whether this string has plural forms.</summary>
    public bool IsPlural { get; }

    /// <summary>The plain text, or the <see cref="PluralCategory.Other"/> form (else the first form) of a plural string.</summary>
    public string Text => _forms[(int)PluralCategory.Other] ?? First();

    /// <summary>
    /// The form for <paramref name="category"/>; a missing form falls back to <see cref="PluralCategory.Other"/>, then to
    /// the first form given. A plain string returns its text for every category.
    /// </summary>
    public string Form(PluralCategory category) => _forms[(int)category] ?? Text;

    /// <summary>The form for <paramref name="category"/> if this string defines it.</summary>
    public bool TryGetForm(PluralCategory category, out string text)
    {
        text = _forms[(int)category]!;
        return text != null;
    }

    /// <summary>Every distinct text of the string (one, or one per plural form).</summary>
    public IEnumerable<string> AllForms()
    {
        foreach (var f in _forms)
            if (f != null) yield return f;
    }

    private string First()
    {
        foreach (var f in _forms)
            if (f != null) return f;
        return "";
    }
}

/// <summary>
/// A table of localized strings for one locale: key to <see cref="LocalizedString"/>. Load it as an asset from a
/// <c>.strings.json</c> file (what <see cref="Localizer"/> does), or build it in code.
/// </summary>
/// <remarks>
/// The file format:
/// <code>
/// {
///   "locale": "en",
///   "strings": {
///     "menu.play": "Play",
///     "hud.greeting": "Hello, {name}!",
///     "inventory.items": { "one": "{0} item", "other": "{0} items" }
///   }
/// }
/// </code>
/// <c>locale</c> is optional: without it the table's locale is the file name before <c>.strings.json</c>. A plural
/// value is an object with any of the keys <c>zero</c>, <c>one</c>, <c>two</c>, <c>few</c>, <c>many</c> and
/// <c>other</c>. Keys are case-sensitive. Nested objects that aren't plural forms are flattened with dots
/// (<c>{"menu": {"play": "Play"}}</c> is the key <c>menu.play</c>).
/// </remarks>
public sealed class StringTable
{
    /// <summary>The file suffix string tables are loaded from.</summary>
    public const string Extension = ".strings.json";

    private readonly Dictionary<string, LocalizedString> _entries;

    /// <summary>Creates an empty table for <paramref name="locale"/>.</summary>
    public StringTable(string locale)
    {
        ArgumentException.ThrowIfNullOrEmpty(locale);
        Locale = locale;
        _entries = new Dictionary<string, LocalizedString>(StringComparer.Ordinal);
    }

    /// <summary>The locale code, such as <c>en</c> or <c>pt-BR</c>.</summary>
    public string Locale { get; }

    /// <summary>The strings, by key.</summary>
    public IReadOnlyDictionary<string, LocalizedString> Entries => _entries;

    /// <summary>The number of keys.</summary>
    public int Count => _entries.Count;

    /// <summary>Adds or replaces a plain string. Returns this table, for chaining.</summary>
    public StringTable Set(string key, string text)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        _entries[key] = new LocalizedString(text);
        return this;
    }

    /// <summary>Adds or replaces a string. Returns this table, for chaining.</summary>
    public StringTable Set(string key, LocalizedString value)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(value);
        _entries[key] = value;
        return this;
    }

    /// <summary>The string for <paramref name="key"/>, if the table has it.</summary>
    public bool TryGet(string key, out LocalizedString value) => _entries.TryGetValue(key, out value!);

    /// <summary>Every text in the table, plural forms included: for gathering the glyphs a font needs.</summary>
    public IEnumerable<string> AllText()
    {
        foreach (var entry in _entries.Values)
            foreach (var form in entry.AllForms())
                yield return form;
    }

    /// <summary>Parses a <c>.strings.json</c> document (see the remarks on <see cref="StringTable"/>).</summary>
    /// <param name="json">The file's text.</param>
    /// <param name="locale">The locale to use when the file has no <c>locale</c> field.</param>
    /// <exception cref="InvalidDataException">The document isn't a valid string table, or has no locale.</exception>
    public static StringTable Parse(string json, string? locale = null)
    {
        ArgumentNullException.ThrowIfNull(json);
        try
        {
            using var doc = JsonDocument.Parse(json.TrimStart((char)0xFEFF), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("A string table must be a JSON object.");
            if (root.TryGetProperty("locale", out var loc) && loc.ValueKind == JsonValueKind.String && loc.GetString() is { Length: > 0 } named)
                locale = named;
            if (string.IsNullOrEmpty(locale)) throw new InvalidDataException("A string table needs a \"locale\" (or a file named <locale>.strings.json).");
            var table = new StringTable(locale);
            if (root.TryGetProperty("strings", out var strings))
            {
                if (strings.ValueKind != JsonValueKind.Object) throw new InvalidDataException("\"strings\" must be an object.");
                Read(table, strings, "");
            }
            return table;
        }
        catch (JsonException e)
        {
            throw new InvalidDataException($"Invalid string table JSON: {e.Message}", e);
        }
    }

    private static void Read(StringTable table, JsonElement obj, string prefix)
    {
        foreach (var p in obj.EnumerateObject())
        {
            var key = prefix + p.Name;
            switch (p.Value.ValueKind)
            {
                case JsonValueKind.String:
                    table.Set(key, p.Value.GetString()!);
                    break;
                case JsonValueKind.Object when IsPluralObject(p.Value):
                    var forms = new Dictionary<PluralCategory, string>();
                    foreach (var f in p.Value.EnumerateObject())
                    {
                        if (f.Value.ValueKind != JsonValueKind.String) throw new InvalidDataException($"Plural form '{f.Name}' of '{key}' must be a string.");
                        forms[Category(f.Name)] = f.Value.GetString()!;
                    }
                    table.Set(key, new LocalizedString(forms));
                    break;
                case JsonValueKind.Object:
                    Read(table, p.Value, key + ".");
                    break;
                default:
                    throw new InvalidDataException($"The value of '{key}' must be a string or an object of plural forms.");
            }
        }
    }

    private static bool IsPluralObject(JsonElement obj)
    {
        var any = false;
        foreach (var f in obj.EnumerateObject())
        {
            if (!TryCategory(f.Name, out _)) return false;
            any = true;
        }
        return any;
    }

    private static PluralCategory Category(string name) =>
        TryCategory(name, out var c) ? c : throw new InvalidDataException($"Unknown plural form '{name}'.");

    private static bool TryCategory(string name, out PluralCategory category)
    {
        category = name switch
        {
            "zero" => PluralCategory.Zero,
            "one" => PluralCategory.One,
            "two" => PluralCategory.Two,
            "few" => PluralCategory.Few,
            "many" => PluralCategory.Many,
            "other" => PluralCategory.Other,
            _ => (PluralCategory)(-1),
        };
        return category >= 0;
    }

    /// <summary>The locale a file name implies: <c>strings/pt-BR.strings.json</c> gives <c>pt-BR</c>.</summary>
    internal static string? LocaleFromPath(string path)
    {
        var q = path.IndexOf('?');
        if (q >= 0) path = path[..q];
        var name = Path.GetFileName(path);
        return name.EndsWith(Extension, StringComparison.OrdinalIgnoreCase) ? name[..^Extension.Length] : null;
    }
}

/// <summary>Loads <c>.strings.json</c> files as <see cref="StringTable"/> assets. Registered by <see cref="LocalizationPlugin"/>.</summary>
internal sealed class StringTableLoader : IAssetLoader<StringTable>
{
    public IReadOnlyList<string> Extensions { get; } = [".json"];

    public StringTable? LoadOnWorker(AssetLoadContext context)
    {
        var bytes = context.ReadAllBytes();
        return StringTable.Parse(System.Text.Encoding.UTF8.GetString(bytes), StringTable.LocaleFromPath(context.Path));
    }
}

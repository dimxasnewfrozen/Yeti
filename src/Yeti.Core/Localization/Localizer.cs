using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Yeti.Assets;

namespace Yeti.Localization;

/// <summary>A named placeholder value for <see cref="Localizer.Get(string, LocArg[])"/>: fills <c>{Name}</c>.</summary>
/// <param name="Name">The placeholder's name, without braces.</param>
/// <param name="Value">The value; formatted with the current locale's culture.</param>
public readonly record struct LocArg(string Name, object? Value);

/// <summary>Settings for <see cref="LocalizationPlugin"/> and <see cref="Localizer"/>.</summary>
public sealed record LocalizationConfig
{
    /// <summary>
    /// The folder, relative to the asset root, that holds the string tables: <c>{Directory}/{locale}.strings.json</c>.
    /// Defaults to <c>strings</c>.
    /// </summary>
    public string Directory { get; init; } = "strings";

    /// <summary>The last locale of every fallback chain, and the starting locale. Defaults to <c>en</c>.</summary>
    public string DefaultLocale { get; init; } = "en";

    /// <summary>The locale to start in; null (the default) starts in <see cref="DefaultLocale"/>.</summary>
    public string? Locale { get; init; }

    /// <summary>
    /// What a missing key returns: null (the default) returns the key itself, so missing strings are visible but don't
    /// crash; otherwise this text (for example <c>"???"</c>).
    /// </summary>
    public string? MissingText { get; init; }

    /// <summary>
    /// The largest number a placeholder's format may contain (a precision or width such as <c>{0:D9}</c> or
    /// <c>{0:N2}</c>). A translation with a bigger one (<c>{0:D999999999}</c> would build a gigabyte string) is left as
    /// written, like an invalid format. At least 0. Defaults to 64.
    /// </summary>
    public int MaxFormatWidth { get; init; } = 64;
}

/// <summary>
/// Localized strings: the current locale, its fallback chain, lookups with placeholders and plurals, and hot reload of
/// the string tables. A headless resource added by <see cref="LocalizationPlugin"/> (servers can use it too).
/// </summary>
/// <remarks>
/// <para><b>Tables.</b> Each locale has a <c>.strings.json</c> file under <see cref="LocalizationConfig.Directory"/>
/// (see <see cref="StringTable"/> for the format); games can also <see cref="AddTable"/> tables built in code. A lookup
/// tries each locale of <see cref="FallbackChain"/> in turn.</para>
/// <para><b>Fallbacks.</b> <see cref="SetLocale"/> with no explicit chain uses the locale, then its language
/// (<c>pt-BR</c> then <c>pt</c>), then <see cref="LocalizationConfig.DefaultLocale"/>.</para>
/// <para><b>Placeholders.</b> <c>{0}</c>, <c>{1}</c> are positional arguments, <c>{name}</c> a named one
/// (<see cref="LocArg"/>), with an optional .NET format after a colon (<c>{0:N0}</c>). <c>{{</c> and <c>}}</c> are literal
/// braces. Unknown placeholders are left as written. Numbers and dates format with the locale's culture.</para>
/// <para><b>Plurals.</b> <see cref="GetPlural"/> picks the form by <see cref="PluralRules"/> for the language of the
/// table the string came from; the count is <c>{0}</c> and <c>{count}</c>, other arguments follow from <c>{1}</c>.</para>
/// <para><b>Changes.</b> <see cref="Version"/> grows and <see cref="Changed"/> fires whenever the strings change: a
/// locale switch, an added table, or a hot-reloaded file. UI text that names a key updates by itself; code that
/// formats strings should redo it then.</para>
/// <para>Lookups without arguments allocate nothing. Right-to-left text and shaping are out of scope (see the
/// localization guide).</para>
/// </remarks>
public sealed class Localizer
{
    private readonly AssetServer? _assets;
    private readonly ILogger _log;
    private readonly List<StringTable> _codeTables = [];
    private readonly List<(string Locale, int Id, int Revision)> _loaded = [];
    private readonly Dictionary<string, (LocalizedString Value, string Locale)> _merged = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Func<double, PluralCategory>> _pluralRules = new(StringComparer.OrdinalIgnoreCase);
    private string[] _chain;
    private CultureInfo _culture = CultureInfo.InvariantCulture;

    /// <summary>Creates a localizer; with <paramref name="assets"/> it loads and hot-reloads string table files.</summary>
    public Localizer(AssetServer? assets = null, LocalizationConfig? config = null, ILogger? log = null)
    {
        _assets = assets;
        Config = config ?? new LocalizationConfig();
        ArgumentOutOfRangeException.ThrowIfNegative(Config.MaxFormatWidth, nameof(LocalizationConfig.MaxFormatWidth));
        _log = log ?? NullLogger.Instance;
        Locale = Config.Locale ?? Config.DefaultLocale;
        _chain = DefaultChain(Locale);
    }

    /// <summary>The settings this localizer was made with.</summary>
    public LocalizationConfig Config { get; }

    /// <summary>The current locale code.</summary>
    public string Locale { get; private set; }

    /// <summary>The locales a lookup tries, in order: the current locale first.</summary>
    public IReadOnlyList<string> FallbackChain => _chain;

    /// <summary>Grows by one every time the strings change (locale switch, added table, hot reload).</summary>
    public int Version { get; private set; }

    /// <summary>Raised after the strings change, on the main thread.</summary>
    public event Action<Localizer>? Changed;

    /// <summary>The culture numbers and dates are formatted with: the current locale's, or invariant if .NET doesn't know it.</summary>
    public CultureInfo Culture => _culture;

    /// <summary>
    /// Switches to <paramref name="locale"/> and loads its tables (and those of its fallbacks) from
    /// <see cref="LocalizationConfig.Directory"/>. A locale without a file is skipped in lookups.
    /// </summary>
    /// <param name="locale">A locale code such as <c>en</c>, <c>de</c> or <c>pt-BR</c>.</param>
    /// <param name="fallbacks">An explicit fallback chain after <paramref name="locale"/>; none uses the default chain (see the remarks on <see cref="Localizer"/>).</param>
    public void SetLocale(string locale, params string[] fallbacks)
    {
        ArgumentException.ThrowIfNullOrEmpty(locale);
        Locale = locale;
        _chain = fallbacks is { Length: > 0 } ? Distinct([locale, .. fallbacks]) : DefaultChain(locale);
        try { _culture = CultureInfo.GetCultureInfo(locale); }
        catch (CultureNotFoundException) { _culture = CultureInfo.InvariantCulture; }
        LoadFiles();
        Rebuild();
    }

    /// <summary>Adds a table built in code; it takes part in lookups for its locale, before a file's table of the same locale.</summary>
    public void AddTable(StringTable table)
    {
        ArgumentNullException.ThrowIfNull(table);
        _codeTables.Add(table);
        Rebuild();
    }

    /// <summary>Removes a table added with <see cref="AddTable"/>.</summary>
    public bool RemoveTable(StringTable table)
    {
        if (!_codeTables.Remove(table)) return false;
        Rebuild();
        return true;
    }

    /// <summary>Replaces the plural rule of a language (<c>de</c>, <c>pt</c>), for languages <see cref="PluralRules"/> lacks or treats differently than the game wants.</summary>
    public void SetPluralRule(string language, Func<double, PluralCategory> rule)
    {
        ArgumentException.ThrowIfNullOrEmpty(language);
        ArgumentNullException.ThrowIfNull(rule);
        _pluralRules[PluralRules.Language(language)] = rule;
    }

    /// <summary>The plural category of <paramref name="count"/> in <paramref name="locale"/> (default: the current locale).</summary>
    public PluralCategory PluralCategoryOf(double count, string? locale = null)
    {
        locale ??= Locale;
        return _pluralRules.TryGetValue(PluralRules.Language(locale), out var rule) ? rule(count) : PluralRules.Select(locale, count);
    }

    /// <summary>Whether any locale in the chain has <paramref name="key"/>.</summary>
    public bool Has(string key) => key != null && _merged.ContainsKey(key);

    /// <summary>The string for <paramref name="key"/> (its plain text, or its <c>other</c> form), unformatted.</summary>
    public bool TryGet(string key, out string text)
    {
        if (key != null && _merged.TryGetValue(key, out var v))
        {
            text = v.Value.Text;
            return true;
        }
        text = "";
        return false;
    }

    /// <summary>
    /// The string for <paramref name="key"/>, unformatted (placeholders are left as written), or the missing text
    /// (<see cref="LocalizationConfig.MissingText"/>, the key by default). Allocates nothing.
    /// </summary>
    public string Get(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return TryGet(key, out var text) ? text : Missing(key);
    }

    /// <summary>The string for <paramref name="key"/> with positional placeholders <c>{0}</c>, <c>{1}</c> filled.</summary>
    public string Get(string key, params object?[] args)
    {
        ArgumentNullException.ThrowIfNull(key);
        return TryGet(key, out var text) ? Format(text, args, []) : Missing(key);
    }

    /// <summary>The string for <paramref name="key"/> with named placeholders <c>{name}</c> filled (and positional ones, by argument order).</summary>
    public string Get(string key, params LocArg[] args)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!TryGet(key, out var text)) return Missing(key);
        var values = new object?[args.Length];
        for (var i = 0; i < args.Length; i++) values[i] = args[i].Value;
        return Format(text, values, args);
    }

    /// <summary>
    /// The plural form of <paramref name="key"/> for <paramref name="count"/>, formatted: <c>{0}</c> and <c>{count}</c>
    /// are the count, <paramref name="args"/> are <c>{1}</c> onwards. A plain (non-plural) string is just formatted.
    /// </summary>
    public string GetPlural(string key, double count, params object?[] args)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!_merged.TryGetValue(key, out var v)) return Missing(key);
        var text = v.Value.Form(PluralCategoryOf(count, v.Locale));
        var values = new object?[args.Length + 1];
        values[0] = count;
        Array.Copy(args, 0, values, 1, args.Length);
        return Format(text, values, [new LocArg("count", count)]);
    }

    /// <summary>
    /// Formats <paramref name="text"/> with the current culture: <c>{0}</c> from <paramref name="positional"/>,
    /// <c>{name}</c> from <paramref name="named"/>, <c>{{</c>/<c>}}</c> as braces. Unknown placeholders stay as written.
    /// </summary>
    public string Format(string text, object?[] positional, LocArg[] named)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.IndexOf('{') < 0 && text.IndexOf('}') < 0) return text;
        var sb = new StringBuilder(text.Length + 16);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '}')
            {
                sb.Append('}');
                if (i + 1 < text.Length && text[i + 1] == '}') i++;
                continue;
            }
            if (c != '{')
            {
                sb.Append(c);
                continue;
            }
            if (i + 1 < text.Length && text[i + 1] == '{')
            {
                sb.Append('{');
                i++;
                continue;
            }
            var close = text.IndexOf('}', i + 1);
            if (close < 0)
            {
                sb.Append(text, i, text.Length - i);
                break;
            }
            var inner = text.AsSpan(i + 1, close - i - 1);
            var colon = inner.IndexOf(':');
            var name = colon < 0 ? inner : inner[..colon];
            var format = colon < 0 ? null : inner[(colon + 1)..].ToString();
            if (TryArg(name, positional, named, out var value) && TryFormat(value, format, out var formatted)) sb.Append(formatted);
            else sb.Append(text, i, close - i + 1); // unknown, or a format the value refuses: the placeholder as written
            i = close;
        }
        return sb.ToString();
    }

    /// <summary>
    /// Formats one value; false when the format is invalid for it or asks for more than
    /// <see cref="LocalizationConfig.MaxFormatWidth"/> digits, so a bad translation never throws into UI code.
    /// </summary>
    private bool TryFormat(object? value, string? format, out string? text)
    {
        text = null;
        if (value is not IFormattable f)
        {
            text = value?.ToString();
            return true;
        }
        if (format != null && !WithinWidth(format, Config.MaxFormatWidth)) return false;
        try
        {
            text = f.ToString(format, _culture);
            return true;
        }
        catch (Exception e) when (e is FormatException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>Whether every run of digits in <paramref name="format"/> is at most <paramref name="max"/>.</summary>
    private static bool WithinWidth(string format, int max)
    {
        var run = 0L;
        foreach (var c in format)
        {
            if (char.IsAsciiDigit(c))
            {
                run = run * 10 + (c - '0');
                if (run > max) return false;
            }
            else run = 0;
        }
        return true;
    }

    private static bool TryArg(ReadOnlySpan<char> name, object?[] positional, LocArg[] named, out object? value)
    {
        if (int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out var index))
        {
            if (index < positional.Length)
            {
                value = positional[index];
                return true;
            }
        }
        else
            foreach (var arg in named)
                if (name.SequenceEqual(arg.Name))
                {
                    value = arg.Value;
                    return true;
                }
        value = null;
        return false;
    }

    /// <summary>Checks the loaded table files for hot reloads. Called once a frame by <see cref="LocalizationPlugin"/>.</summary>
    public void Update()
    {
        if (_assets == null) return;
        var changed = false;
        for (var i = 0; i < _loaded.Count; i++)
        {
            var (locale, id, revision) = _loaded[i];
            var now = _assets.GetRevision(id);
            if (now == revision) continue;
            _loaded[i] = (locale, id, now);
            changed = true;
        }
        if (changed) Rebuild();
    }

    private string Missing(string key) => Config.MissingText ?? key;

    private string[] DefaultChain(string locale)
    {
        var language = PluralRules.Language(locale);
        return Distinct([locale, language, Config.DefaultLocale]);
    }

    private static string[] Distinct(string[] items)
    {
        var list = new List<string>(items.Length);
        foreach (var s in items)
            if (!string.IsNullOrEmpty(s) && !list.Exists(x => string.Equals(x, s, StringComparison.OrdinalIgnoreCase)))
                list.Add(s);
        return list.ToArray();
    }

    /// <summary>The asset path of a locale's table file.</summary>
    public string PathOf(string locale) =>
        string.IsNullOrEmpty(Config.Directory) ? locale + StringTable.Extension : Config.Directory.TrimEnd('/', '\\') + "/" + locale + StringTable.Extension;

    private void LoadFiles()
    {
        if (_assets == null) return;
        var old = _loaded.ToArray();
        _loaded.Clear();
        foreach (var locale in _chain)
        {
            var path = PathOf(locale);
            string full;
            try { full = _assets.ResolvePath(path); }
            catch (ArgumentException) { continue; }
            if (!_assets.Files.Exists(full))
            {
                _log.LogDebug("No string table for locale {Locale} ({Path}).", locale, path);
                continue;
            }
            try
            {
                var id = _assets.LoadNow<StringTable>(path);
                _loaded.Add((locale, id, _assets.GetRevision(id)));
            }
            catch (Exception e) when (e is InvalidDataException or IOException or NotSupportedException)
            {
                _log.LogError("Could not load the string table {Path}: {Error}", path, e.Message);
            }
        }
        foreach (var (_, id, _) in old) _assets.Release(id); // after the new loads, so shared tables stay loaded
    }

    private void Rebuild()
    {
        _merged.Clear();
        foreach (var locale in _chain)
        {
            foreach (var table in _codeTables)
                if (string.Equals(table.Locale, locale, StringComparison.OrdinalIgnoreCase)) Merge(table, locale);
            if (_assets != null)
                foreach (var (l, id, _) in _loaded)
                    if (l == locale && _assets.TryGet<StringTable>(id, out var table)) Merge(table, locale);
        }
        Version++;
        Changed?.Invoke(this);
    }

    private void Merge(StringTable table, string locale)
    {
        foreach (var (key, value) in table.Entries) _merged.TryAdd(key, (value, locale));
    }
}

/// <summary>
/// Adds the <see cref="Localizer"/> resource: registers the <c>.strings.json</c> loader, loads the starting locale and
/// applies hot reloads in <see cref="Phase.First"/>. Opt-in: add it to games that localize. Headless.
/// </summary>
public sealed class LocalizationPlugin(LocalizationConfig? config = null) : IPlugin
{
    /// <inheritdoc />
    public void Build(App app)
    {
        app.Resources.TryGet<AssetServer>(out var assets);
        if (assets != null && !assets.HasLoader<StringTable>()) assets.Register(new StringTableLoader());
        var localizer = app.Resources.GetOrInsert(() => new Localizer(assets, config, app.CreateLogger<Localizer>()));
        app.OnStartup(_ => localizer.SetLocale(localizer.Locale));
        app.AddSystem(Phase.First, new LocalizerSystem(localizer), SystemOrder.Engine + 50); // after the asset server's update
    }

    /// <summary>Applies hot reloads of the string tables.</summary>
    private sealed class LocalizerSystem(Localizer localizer) : GameSystem
    {
        protected override void OnUpdate() => localizer.Update();
    }
}

using System.Globalization;
using Yeti.Localization;
using Yeti.Testing;

namespace Yeti.Tests.Localization;

/// <summary>M18 localization: string tables, lookups, fallbacks, placeholders, plurals and hot reload (headless).</summary>
public class LocalizationTests
{
    private const string English = """
        {
          "locale": "en",
          "strings": {
            "menu.play": "Play",
            "menu.quit": "Quit",
            "hud.greeting": "Hello, {name}! You have {0} gold.",
            "inventory.items": { "one": "{0} item", "other": "{0} items" },
            "nested": { "deep": { "key": "Deep" } },
            "braces": "{{literal}} {missing} {0:N2}"
          }
        }
        """;

    private const string Portuguese = """
        { "strings": { "menu.play": "Jogar", "inventory.items": { "one": "{0} item", "other": "{0} itens" } } }
        """;

    private const string Brazilian = """
        { "locale": "pt-BR", "strings": { "menu.play": "Jogar!" } }
        """;

    private static TestApp App(MemoryFileProvider? files = null, LocalizationConfig? config = null)
    {
        var options = new TestAppOptions();
        if (files != null) options = options with { Files = files };
        return TestApp.Create(options, app => app.AddPlugin(new LocalizationPlugin(config)));
    }

    private static MemoryFileProvider Files()
    {
        var files = new MemoryFileProvider(Path.Combine(Path.GetTempPath(), "yeti-loc-tests", Guid.NewGuid().ToString("N")));
        files.Write("strings/en.strings.json", English);
        files.Write("strings/pt.strings.json", Portuguese);
        files.Write("strings/pt-BR.strings.json", Brazilian);
        return files;
    }

    [Fact]
    public void A_table_parses_plain_plural_and_nested_strings()
    {
        var table = StringTable.Parse(English);
        Assert.Equal("en", table.Locale);
        Assert.True(table.TryGet("menu.play", out var play));
        Assert.Equal("Play", play.Text);
        Assert.True(table.TryGet("inventory.items", out var items));
        Assert.True(items.IsPlural);
        Assert.Equal("{0} item", items.Form(PluralCategory.One));
        Assert.Equal("{0} items", items.Form(PluralCategory.Few)); // missing forms fall back to other
        Assert.True(table.TryGet("nested.deep.key", out _));
        Assert.Contains("{0} items", table.AllText());
        Assert.Equal("pt", StringTable.Parse(Portuguese, "pt").Locale); // locale from the file name
        Assert.Throws<InvalidDataException>(() => StringTable.Parse(Portuguese));
        Assert.Throws<InvalidDataException>(() => StringTable.Parse("""{ "locale": "en", "strings": { "a": 3 } }"""));
    }

    [Fact]
    public void Lookups_use_the_starting_locale_and_missing_keys_return_the_key()
    {
        using var t = App(Files());
        var loc = t.Get<Localizer>();
        Assert.Equal("en", loc.Locale);
        Assert.Equal("Play", loc.Get("menu.play"));
        Assert.Same(loc.Get("menu.play"), loc.Get("menu.play")); // cached: no allocation per lookup
        Assert.Equal("no.such.key", loc.Get("no.such.key"));
        Assert.False(loc.Has("no.such.key"));
    }

    [Fact]
    public void Missing_text_is_configurable()
    {
        using var t = App(Files(), new LocalizationConfig { MissingText = "???" });
        Assert.Equal("???", t.Get<Localizer>().Get("no.such.key"));
    }

    [Fact]
    public void A_locale_falls_back_to_its_language_then_the_default()
    {
        using var t = App(Files());
        var loc = t.Get<Localizer>();
        loc.SetLocale("pt-BR");
        Assert.Equal(["pt-BR", "pt", "en"], loc.FallbackChain);
        Assert.Equal("Jogar!", loc.Get("menu.play"));          // pt-BR
        Assert.Equal("Quit", loc.Get("menu.quit"));            // en (pt has no key)
        Assert.Equal("3 itens", loc.GetPlural("inventory.items", 3)); // pt
        loc.SetLocale("pt-BR", "en");                          // an explicit chain skips pt
        Assert.Equal(["pt-BR", "en"], loc.FallbackChain);
        Assert.Equal("3 items", loc.GetPlural("inventory.items", 3));
        loc.SetLocale("de");                                   // no file: straight to en
        Assert.Equal("Play", loc.Get("menu.play"));
    }

    [Fact]
    public void Placeholders_fill_positional_and_named_values_with_the_locale_s_culture()
    {
        using var t = App(Files());
        var loc = t.Get<Localizer>();
        Assert.Equal("Hello, Ada! You have 12 gold.", loc.Get("hud.greeting", new LocArg("gold", 12), new LocArg("name", "Ada"))); // {0}: the first argument
        Assert.Equal("Hello, {name}! You have 7 gold.", loc.Get("hud.greeting", 7)); // unknown names stay
        Assert.Equal("{literal} {missing} 1,234.50", loc.Get("braces", 1234.5));
        loc.SetLocale("de");
        Assert.Equal(CultureInfo.GetCultureInfo("de"), loc.Culture);
        Assert.Equal("{literal} {missing} 1.234,50", loc.Get("braces", 1234.5));
    }

    [Theory]
    [InlineData("en", 1, PluralCategory.One)]
    [InlineData("en", 0, PluralCategory.Other)]
    [InlineData("en", 1.5, PluralCategory.Other)]
    [InlineData("fr", 0, PluralCategory.One)]
    [InlineData("fr", 1.5, PluralCategory.One)]
    [InlineData("fr", 2, PluralCategory.Other)]
    [InlineData("ru", 1, PluralCategory.One)]
    [InlineData("ru", 21, PluralCategory.One)]
    [InlineData("ru", 11, PluralCategory.Many)]
    [InlineData("ru", 3, PluralCategory.Few)]
    [InlineData("ru", 13, PluralCategory.Many)]
    [InlineData("ru", 25, PluralCategory.Many)]
    [InlineData("pl", 22, PluralCategory.Few)]
    [InlineData("pl", 21, PluralCategory.Many)]
    [InlineData("cs", 4, PluralCategory.Few)]
    [InlineData("cs", 5, PluralCategory.Other)]
    [InlineData("ja", 1, PluralCategory.Other)]
    [InlineData("ar", 2, PluralCategory.Two)]
    [InlineData("ar", 11, PluralCategory.Many)]
    [InlineData("pt-BR", 0, PluralCategory.One)]
    public void Plural_rules_follow_the_documented_cldr_subset(string locale, double count, PluralCategory expected) =>
        Assert.Equal(expected, PluralRules.Select(locale, count));

    [Fact]
    public void Bad_formats_in_a_translation_fall_back_to_the_placeholder_text()
    {
        var loc = new Localizer();
        loc.AddTable(new StringTable("en")
            .Set("invalid", "Gold: {0:Q}, {0:N2}")             // Q isn't a number format
            .Set("huge", "Gold: {0:D999999999}, {0:D64}")      // would build a gigabyte string; 64 is the cap
            .Set("date", "{0:yyyy-MM-dd}"));
        Assert.Equal("Gold: {0:Q}, 12.00", loc.Get("invalid", 12));
        Assert.Equal("Gold: {0:Q}, 1.50", loc.Get("invalid", 1.5));
        Assert.Equal("Gold: {0:D999999999}, " + new string('0', 62) + "12", loc.Get("huge", 12));
        Assert.Equal("2026-12-18", loc.Get("date", new DateTime(2026, 12, 18)));

        var strict = new Localizer(config: new LocalizationConfig { MaxFormatWidth = 2 });
        strict.AddTable(new StringTable("en").Set("n", "{0:D2} {0:D3}"));
        Assert.Equal("07 {0:D3}", strict.Get("n", 7));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Localizer(config: new LocalizationConfig { MaxFormatWidth = -1 }));
    }

    [Fact]
    public void Plurals_pick_the_form_and_custom_rules_override()
    {
        var loc = new Localizer();
        loc.AddTable(new StringTable("ru").Set("apples", new LocalizedString(new Dictionary<PluralCategory, string>
        {
            [PluralCategory.One] = "{0} яблоко",
            [PluralCategory.Few] = "{count} яблока",
            [PluralCategory.Many] = "{0} яблок",
        })));
        loc.SetLocale("ru");
        Assert.Equal("1 яблоко", loc.GetPlural("apples", 1));
        Assert.Equal("3 яблока", loc.GetPlural("apples", 3));
        Assert.Equal("5 яблок", loc.GetPlural("apples", 5));
        loc.SetPluralRule("ru", _ => PluralCategory.One);
        Assert.Equal("5 яблоко", loc.GetPlural("apples", 5));
    }

    [Fact]
    public void Switching_locale_and_hot_reloading_a_file_bump_the_version()
    {
        var files = Files();
        using var t = App(files);
        var loc = t.Get<Localizer>();
        var changes = 0;
        loc.Changed += _ => changes++;
        var v0 = loc.Version;

        loc.SetLocale("pt");
        Assert.Equal("Jogar", loc.Get("menu.play"));
        Assert.Equal(v0 + 1, loc.Version);

        files.Write("strings/pt.strings.json", """{ "strings": { "menu.play": "Começar" } }""");
        t.WaitForAssets().Step(); // the asset server reloads (on a worker), then the localizer notices in First
        Assert.Equal("Começar", loc.Get("menu.play"));
        Assert.Equal(v0 + 2, loc.Version);
        Assert.Equal(2, changes);
        t.Step();
        Assert.Equal(v0 + 2, loc.Version); // nothing changed: no rebuild
    }

    [Fact]
    public void Code_tables_take_part_and_come_before_files_of_the_same_locale()
    {
        using var t = App(Files());
        var loc = t.Get<Localizer>();
        var extra = new StringTable("en").Set("menu.play", "Start").Set("only.code", "Code");
        loc.AddTable(extra);
        Assert.Equal("Start", loc.Get("menu.play"));
        Assert.Equal("Code", loc.Get("only.code"));
        Assert.True(loc.RemoveTable(extra));
        Assert.Equal("Play", loc.Get("menu.play"));
    }
}

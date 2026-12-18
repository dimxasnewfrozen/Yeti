using Yeti.Localization;
using Yeti.Testing;

namespace Yeti.Tests.Localization;

/// <summary>The Core code from docs/guides/localization.md, compiled and run so the guide stays correct.</summary>
public class LocalizationGuideExampleTests
{
    private const string German = """
        {
          "locale": "de",
          "strings": {
            "menu.play": "Spielen",
            "hud.greeting": "Hallo, {name}!",
            "hud.gold": "{0:N0} Gold",
            "inventory.items": { "one": "{0} Gegenstand", "other": "{0} Gegenstände" },
            "item": { "sword": "<b>Schwert</b>" }
          }
        }
        """;

    [Fact]
    public void The_guide_s_table_and_calls_give_the_documented_results()
    {
        var files = new MemoryFileProvider(Path.Combine(Path.GetTempPath(), "yeti-loc-guide", Guid.NewGuid().ToString("N")));
        files.Write("strings/de.strings.json", German);
        files.Write("strings/en.strings.json", """{ "strings": { "menu.play": "Play" } }""");
        using var t = TestApp.Create(new TestAppOptions { Files = files }, Setup);
        var loc = t.Get<Localizer>();
        Assert.Equal("Spielen", loc.Get("menu.play"));
        Assert.Equal("Hallo, Ada!", loc.Get("hud.greeting", new LocArg("name", "Ada")));
        Assert.Equal("12.500 Gold", loc.Get("hud.gold", 12500));
        Assert.Equal("3 Gegenstände", loc.GetPlural("inventory.items", 3));
        Assert.Equal("<b>Schwert</b>", loc.Get("item.sword"));
        loc.SetLocale("pt-BR");
        Assert.Equal(["pt-BR", "pt", "en"], loc.FallbackChain);
        Assert.Equal("Play", loc.Get("menu.play"));

        Lithuanian(loc);
        Assert.Equal(PluralCategory.Few, loc.PluralCategoryOf(3, "lt"));
        Assert.Equal(PluralCategory.One, loc.PluralCategoryOf(21, "lt"));
    }

    private static void Setup(App app)
    {
        app.AddPlugin(new LocalizationPlugin(new LocalizationConfig
        {
            Directory = "strings",   // where the tables are (the default)
            DefaultLocale = "en",    // the end of every fallback chain (the default)
            Locale = "de",           // where to start; null starts in DefaultLocale
        }));
    }

    private static void Lithuanian(Localizer loc)
    {
        loc.SetPluralRule("lt", n => n % 10 == 1 && n % 100 != 11 ? PluralCategory.One
            : n % 10 >= 2 && (n % 100 < 10 || n % 100 >= 20) ? PluralCategory.Few : PluralCategory.Other);
    }
}

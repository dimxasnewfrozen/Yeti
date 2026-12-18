# Localization

Yeti's localization is **headless**: string tables, lookups, placeholders and plurals live in Core (`Yeti.Localization`), so servers and shared gameplay code can use them too. The client's UI adds keyed text that follows the locale, and fonts get a helper that bakes exactly the glyphs a language needs.

## String tables

Each locale is one `.strings.json` file under `strings/` in your assets:

```json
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
```

- `locale` is optional: without it, the file name decides (`strings/de.strings.json` is `de`).
- A plural value is an object of CLDR forms: `zero`, `one`, `two`, `few`, `many`, `other`. Always give `other`.
- Other nested objects flatten into dotted keys (`item.sword`).
- Values may use rich text markup ([Game UI](ui.md#rich-text)); it is kept as written.

## The Localizer

Add `LocalizationPlugin` (it is opt-in) and read strings through the `Localizer` resource:

```csharp
using Yeti;
using Yeti.Localization;

app.AddPlugin(new LocalizationPlugin(new LocalizationConfig
{
    Directory = "strings",   // where the tables are (the default)
    DefaultLocale = "en",    // the end of every fallback chain (the default)
    Locale = "de",           // where to start; null starts in DefaultLocale
}));

var loc = app.Resources.Get<Localizer>();
var play = loc.Get("menu.play");                                // "Spielen"; a missing key returns the key
var hello = loc.Get("hud.greeting", new LocArg("name", "Ada"));  // "Hallo, Ada!"
var gold = loc.Get("hud.gold", 12500);                          // "12.500 Gold": the locale's number format
var items = loc.GetPlural("inventory.items", 3);                // "3 Gegenstände"
loc.SetLocale("pt-BR");                                         // looks in pt-BR, then pt, then en
```

| Feature | How it works |
|---|---|
| **Fallbacks** | `SetLocale("pt-BR")` tries `pt-BR`, then `pt`, then `DefaultLocale`. Pass an explicit chain as extra arguments: `SetLocale("gsw", "de", "en")`. A locale without a file is skipped. |
| **Placeholders** | `{0}`, `{1}` are positional arguments; `{name}` a named `LocArg` (named arguments also count positionally, in order). `{0:N2}` adds a .NET format. `{{` and `}}` are literal braces. Unknown placeholders stay as written, and so does a placeholder whose format is invalid for its value or has a number above `LocalizationConfig.MaxFormatWidth` (64), so a bad translation never throws. |
| **Plurals** | `GetPlural(key, count, args)`: the count is `{0}` and `{count}`, other arguments follow from `{1}`. The form follows the language of the table the string came from. |
| **Missing keys** | Return the key itself, so gaps show up without crashing; `LocalizationConfig.MissingText` changes that. |
| **Code tables** | `loc.AddTable(new StringTable("en").Set("key", "text"))` for generated or test strings; they come before a file of the same locale. |
| **Hot reload** | Saving a `.strings.json` reloads it while the game runs. |
| **Changes** | `Version` grows and `Changed` fires on every locale switch, added table and reload. |

`Get(key)` without arguments returns a cached string and allocates nothing; formatting allocates the new string, so do it when values or the locale change, not every frame.

### Plural rules

`PluralRules` implements a documented subset of CLDR: no plural forms (ja, zh, ko, vi, th, id, ms), one for 0 and 1 (fr, pt), the East Slavic rules (ru, uk, be), Polish, Czech and Slovak, Arabic's six forms, and "one for exactly 1" for everything else (English, German, Spanish, Italian, Dutch, the Nordic languages and more). Fractions are `other` except where the language says otherwise. Add or replace a language:

```csharp
loc.SetPluralRule("lt", n => n % 10 == 1 && n % 100 != 11 ? PluralCategory.One
    : n % 10 >= 2 && (n % 100 < 10 || n % 100 >= 20) ? PluralCategory.Few : PluralCategory.Other);
```

## Localized UI text

Give a `UiText` a `Key` instead of fixed text. The UI looks it up every frame, so the label changes as soon as the locale does, and when a table is hot-reloaded:

```csharp
var title = world.CreateEntity(UiRect.TopCenter(new Vector2(0, 40), new Vector2(600, 60)),
    new UiText("", 40) { Key = "menu.title", Markup = true });
```

The keyed string is used unformatted. For placeholders and plurals, format in code and set `Text` when `Localizer.Version` changes:

```csharp
if (lastVersion != loc.Version || lastCoins != coins)
{
    (lastVersion, lastCoins) = (loc.Version, coins);
    coinLabel.Get<UiText>().Text = loc.GetPlural("hud.coins", coins);
}
```

Item names in your own data (tooltips in a slot grid, say) are the same: keep the key in your data and rebuild the text on `Changed`.

## Fonts per locale

A font only draws the glyphs it was rasterized with (`FontOptions.Glyphs`, ASCII by default). Load a font per script with the ranges that language needs, and, for scripts with thousands of characters, exactly the characters your tables use:

```csharp
using Yeti.Graphics;

var latin = fonts.Load("fonts/ui.ttf", new FontOptions
{
    Size = 32,
    Glyphs = [UnicodeRanges.Ascii, UnicodeRanges.Latin1, UnicodeRanges.LatinExtendedA, UnicodeRanges.Cyrillic],
});

// Japanese: only the characters the ja table uses (markup tags are skipped, ASCII is included).
var jaTable = assets.TryGet<StringTable>(assets.LoadNow<StringTable>("strings/ja.strings.json"), out var t) ? t : new StringTable("ja");
var japanese = fonts.Load("fonts/noto-sans-jp.ttf", new FontOptions { Size = 32, Glyphs = UnicodeRanges.FromStringTables([jaTable]) });
```

Switch the font your `UiText`s use when you switch to a locale whose script it covers. Strings the player types (names, chat) can need glyphs no table has: give them a font with a broad range, or show a fallback.

## Limits

- **Right-to-left and shaping are out of scope.** Text draws left to right, one glyph per codepoint. Arabic and Hebrew render reversed and unjoined, and Indic clusters, ligatures and positioned combining marks are not shaped. Plural rules for those languages work; display does not.
- Plural rules are the documented subset above, not the full CLDR data.
- `LocalizationPlugin` only loads one file per locale (`{Directory}/{locale}.strings.json`); split big tables with code tables or merge them at build time.

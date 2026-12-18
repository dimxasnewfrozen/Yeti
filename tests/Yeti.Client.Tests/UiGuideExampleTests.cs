using System.Numerics;
using Yeti.Assets;
using Yeti.Graphics;
using Yeti.Localization;
using Yeti.UI;

namespace Yeti.Client.Tests;

/// <summary>
/// The code from docs/guides/ui.md and the client parts of docs/guides/localization.md, compiled so the guides stay
/// correct. The snippets need a window or a running game, so most are compiled, not run.
/// </summary>
public class UiGuideExampleTests
{
    [Fact]
    public void The_guide_defaults_match_the_code()
    {
        var world = new UiWorldSpace();
        Assert.Equal((128f, 1, 0f), (world.CullMargin, world.OcclusionInterval, world.OccludedAlpha));
        var grids = new UiSlotGrids();
        Assert.Equal(6f, grids.DragThreshold);
        Assert.Equal(256, new FloatingText().Capacity);
        Assert.Equal(int.MinValue, new FloatingText().CanvasOrder);
        Assert.Equal(0.4f, new UiTheme().TooltipDelay);
    }

    // ---- docs/guides/ui.md

    internal static void Basics(App app, World world)
    {
        var canvas = world.CreateEntity(new UiCanvas());                       // 1280x720 reference, scales with the window
        var play = world.CreateEntity(UiRect.Center(new Vector2(240, 56)), new UiButton(), new UiText("Play", 28));
        canvas.AddChild(play);

        // In an Update system:
        if (app.Resources.Get<UiEvents>().WasClicked(play)) { /* start the game */ }
    }

    internal static void Nameplates(World world, Entity enemy, float health, float maxHealth)
    {
        var plates = world.CreateEntity(new UiCanvas());
        var plate = world.CreateEntity(
            UiRect.BottomCenter(Vector2.Zero, new Vector2(120, 34)),
            new UiWorldAnchor(enemy, worldOffset: new Vector3(0, 2.1f, 0))
            {
                ReferenceDistance = 14, MinScale = 0.45f, MaxScale = 1.2f, // full size at 14 m, smaller further away
                FadeStart = 35, FadeEnd = 55,                               // fade out, then hide
            });
        var name = world.CreateEntity(UiRect.StretchHorizontal(20), new UiText("Goblin", 18));
        var back = world.CreateEntity(UiRect.StretchHorizontal(10, 22), new UiPanel(new Color(20, 20, 24, 220)));
        var fill = world.CreateEntity(UiRect.Stretch(new Vector4(1)), new UiPanel(new Color(90, 220, 110)));
        back.AddChild(fill);
        plate.AddChild(name);
        plate.AddChild(back);
        plates.AddChild(plate);

        // When the enemy takes damage, shrink the bar:
        fill.Get<UiRect>().AnchorMax.X = health / maxHealth;
    }

    /// <summary>Stands in for <c>PhysicsWorld3D</c>, which the client tests don't reference: same call shape.</summary>
    internal sealed class FakePhysics
    {
        public bool Raycast(Vector3 origin, Vector3 direction, float distance, out FakeHit hit)
        {
            hit = default;
            return false;
        }
    }

    internal readonly record struct FakeHit(Entity Entity);

    internal static void Occlusion(App app, FakePhysics physics)
    {
        var worldUi = app.Resources.Get<UiWorldSpace>();
        worldUi.Occlusion = (from, to, target) =>
            physics.Raycast(from, to - from, Vector3.Distance(from, to) - 0.2f, out var hit) && hit.Entity != target;
        worldUi.OcclusionInterval = 4; // test each anchor every 4th frame (staggered), keep the last answer in between
        worldUi.OccludedAlpha = 0.3f;  // draw occluded plates faintly instead of hiding them
    }

    internal static void Floating(App app, Vector3 hitPoint)
    {
        var floating = app.Resources.Get<FloatingText>();
        var damage = new FloatingTextStyle { Color = new Color(255, 230, 120), Size = 26 };
        var critical = new FloatingTextStyle { Color = new Color(255, 80, 60), Size = 40, PopScale = 1.8f, Duration = 1.2f };
        var heal = new FloatingTextStyle { Color = new Color(90, 230, 110), Prefix = "+" };

        floating.Spawn(hitPoint, 17, damage);       // numbers format into the entry's own buffer: no allocation
        floating.Spawn(hitPoint, 42, critical);
        floating.Spawn(hitPoint, "Blocked!", damage);
        floating.CanvasOrder = 1;                   // draw over canvases ordered below 1 (nameplates), under the rest
        _ = heal;
    }

    internal static void Rich(App app, World world, Texture coinTexture, Texture iconAtlas, Font regular, Font boldFont, Font italicFont, string playerName)
    {
        var rich = app.Resources.Get<RichText>();
        rich.SetIcon("gold", coinTexture);                                   // the whole texture
        rich.SetIconGrid(iconAtlas, new Vector2(32, 32), columns: 8, "sword", "shield", "potion");
        rich.SetFontVariants(regular, bold: boldFont, italic: italicFont);   // otherwise bold and italic are faked
        rich.SetColor("rare", new Color(80, 140, 255));

        var label = world.CreateEntity(UiRect.TopLeft(new Vector2(20, 20), new Vector2(400, 60)),
            new UiText("<b>Sword</b> of <color=rare>Embers</color>\nWorth 40 <icon=gold>  <link=shop>Buy</link>", 20)
            {
                Markup = true, Wrap = true, Align = TextAlign.TopLeft,
            });

        // In an Update system:
        foreach (var click in app.Resources.Get<UiEvents>().LinkClicked)
            if (click.Id == "shop") { /* open the shop */ }

        var safe = RichText.Escape(playerName); // show text you don't control literally
        _ = (label, safe);
    }

    internal static void Grids(App app, World world, Entity canvas, Texture swordIcon, Texture potionIcon)
    {
        var bagGrid = new UiSlotGrid(columns: 6, rows: 4, slotSize: 56, spacing: 6);
        var bag = world.CreateEntity(UiRect.TopRight(new Vector2(-20, 80), bagGrid.Size), bagGrid);
        canvas.AddChild(bag);

        var bagData = new UiSlotGridData(bagGrid.SlotCount);
        bagData.Set(0, new UiSlotContent(swordIcon, count: 1, tooltip: "<b>Iron sword</b>\nDamage <color=gold>12</color>"));
        bagData.Set(1, new UiSlotContent(potionIcon, count: 7));
        var grids = app.Resources.Get<UiSlotGrids>();
        grids.SetSource(bag, bagData);

        foreach (var e in grids.Events)
        {
            switch (e.Kind)
            {
                case UiSlotEventKind.Drop when e.TargetGrid == bag && e.Grid == bag:
                    bagData.Swap(e.Slot, e.TargetSlot);   // or merge stacks, refuse, equip...
                    break;
                case UiSlotEventKind.Drop when e.TargetGrid == default:
                    /* dropped outside every grid: throw it on the ground? */
                    break;
                case UiSlotEventKind.Clicked when e.Button == 1:
                    /* right click: use the item */
                    break;
            }
        }
    }

    // ---- docs/guides/localization.md (client parts)

    internal static void KeyedText(World world, Localizer loc, Entity coinLabel, int coins, ref int lastVersion, ref int lastCoins)
    {
        var title = world.CreateEntity(UiRect.TopCenter(new Vector2(0, 40), new Vector2(600, 60)),
            new UiText("", 40) { Key = "menu.title", Markup = true });

        if (lastVersion != loc.Version || lastCoins != coins)
        {
            (lastVersion, lastCoins) = (loc.Version, coins);
            coinLabel.Get<UiText>().Text = loc.GetPlural("hud.coins", coins);
        }
        _ = title;
    }

    internal static void FontsPerLocale(Fonts fonts, AssetServer assets)
    {
        var latin = fonts.Load("fonts/ui.ttf", new FontOptions
        {
            Size = 32,
            Glyphs = [UnicodeRanges.Ascii, UnicodeRanges.Latin1, UnicodeRanges.LatinExtendedA, UnicodeRanges.Cyrillic],
        });

        // Japanese: only the characters the ja table uses (markup tags are skipped, ASCII is included).
        var jaTable = assets.TryGet<StringTable>(assets.LoadNow<StringTable>("strings/ja.strings.json"), out var t) ? t : new StringTable("ja");
        var japanese = fonts.Load("fonts/noto-sans-jp.ttf", new FontOptions { Size = 32, Glyphs = UnicodeRanges.FromStringTables([jaTable]) });
        _ = (latin, japanese);
    }
}

using System.Numerics;
using Yeti.Editor;
using Yeti.Gameplay;
using Yeti.Menus;
using Yeti.Scenes;
using Yeti.UI;
using Yeti.UI.Settings;

namespace Yeti.EditorApp;

/// <summary>
/// Create &gt; UI: the pieces of a HUD, and whole menus with buttons that work. A HUD piece goes on the selected UI element, else on
/// the scene's HUD, which it makes when there is none.
/// </summary>
internal static class UiStartingPoints
{
    private static readonly Color Dark = new(14, 17, 24, 190), Night = new(12, 15, 22, 225), Dim = new(6, 8, 12, 150), Green = new(104, 204, 118), Warm = new(255, 208, 96);

    public static void Register(EditorExtensions extensions)
    {
        Add("Text", Text, "Words on the screen.");
        Add("Panel", static (c, _) => On(c, c.App.World.CreateEntity(new Name("Panel"), UiRect.Center(new Vector2(320, 200)), new UiPanel(Dark))), "A coloured box to put other things on.");
        Add("Picture", Picture, "An image. Choose its texture.");
        Add("Button", static (c, _) => On(c, Button(c, "Button", UiRect.Center(new Vector2(300, 50)), "Button")), "A button. A script on it, or a Menu Button, says what it does.");
        Add("Health Bar", HealthBar, "The player's health, in the bottom left corner.", "gameplay");
        Add("Items", Items, "What the player carries, in the bottom right corner. Give each item its picture.", "gameplay");
        Add("Quest Line", QuestLine, "A line that says what to do now, by conditions such as quest == 1.", "gameplay");
        Add("Main Menu", MainMenu, "A screen with New Game, Continue, Settings and Quit, which opens when the game starts.", "gameplay", "menus");
        Add("Pause Menu", PauseMenu, "A screen with Resume, Save, Settings and Quit to Menu, which opens with Escape.", "gameplay", "menus");
        Add("Settings", Settings, "A screen with graphics, sound and controls. Buttons that open a screen and have none yet open it.", "gameplay", "menus");

        void Add(string name, Func<EditorContext, Vector3, Entity> create, string tooltip, params string[] packages) =>
            extensions.AddCreateItem("UI/" + name, create, tooltip, _ => packages);
    }

    // ---------------------------------------------------------------- pieces

    private static Entity Text(EditorContext context, Vector3 at) => On(context,
        context.App.World.CreateEntity(new Name("Text"), UiRect.Center(new Vector2(300, 40)), new UiText("Text", 24f)));

    private static Entity Picture(EditorContext context, Vector3 at) => On(context,
        context.App.World.CreateEntity(new Name("Picture"), UiRect.Center(new Vector2(128, 128)), new UiImage(default, preserveAspect: true)));

    private static Entity HealthBar(EditorContext context, Vector3 at)
    {
        var world = context.App.World;
        var bar = world.CreateEntity(new Name("Health Bar"), UiRect.BottomLeft(new Vector2(24, -24), new Vector2(300, 26)), new UiPanel(Dark), new UiBlocker(false));
        // The gauge is as wide as its parent times the health left: the part inside the edge.
        var inside = world.CreateEntity(new Name("Inside"), UiRect.Stretch(new Vector4(4)));
        inside.AddChild(world.CreateEntity(new Name("Gauge"), UiRect.Stretch(), new UiPanel(Green), new UiBlocker(false), new HealthGauge()));
        bar.AddChild(inside);
        return On(context, bar);
    }

    private static Entity Items(EditorContext context, Vector3 at)
    {
        var grid = new UiSlotGrid(4, 1, 60, 6) { DragEnabled = false };
        return On(context, context.App.World.CreateEntity(new Name("Items"), UiRect.BottomRight(new Vector2(-24, -24), grid.Size), grid, new ItemSlots()));
    }

    private static Entity QuestLine(EditorContext context, Vector3 at)
    {
        var world = context.App.World;
        var line = world.CreateEntity(new Name("Quest Line"), UiRect.TopLeft(new Vector2(24, 24), new Vector2(540, 44)), new UiPanel(Dark), new UiBlocker(false),
            new ConditionalText { Lines = [new TextWhen { Text = "What to do now" }] });
        line.AddChild(world.CreateEntity(new Name("Text"), UiRect.Stretch(new Vector4(16, 0, 16, 0)), new UiText("What to do now", 22f, TextAlign.Left)));
        return On(context, line);
    }

    /// <summary>Puts an element on the selected one, else on the scene's HUD.</summary>
    private static Entity On(EditorContext context, Entity element)
    {
        var selected = context.State.Selected;
        if (selected.IsAlive && selected.Has<Authored>() && (selected.Has<UiRect>() || selected.Has<UiCanvas>()))
        {
            selected.AddChild(element);
            return element;
        }
        var huds = StartingPoints.Find<Hud>(context.App.World).FindAll(static h => h.Has<UiCanvas>());
        var hud = huds.Count > 0 ? huds[0] : default;
        if (!hud.IsAlive)
        {
            hud = context.App.World.CreateEntity(new Name("HUD"), new UiCanvas(), new Hud());
            Authoring.MarkNew(hud);
            context.RecordCreated(hud);
        }
        hud.AddChild(element);
        return element;
    }

    // ---------------------------------------------------------------- menus

    private static Entity MainMenu(EditorContext context, Vector3 at)
    {
        var world = context.App.World;
        var screen = Screen(context, "Main Menu", 200, new MenuScreen { Opens = ScreenOpens.AtStart, StopsTime = false }, new Color(0, 0, 0, 60));
        var side = world.CreateEntity(new Name("Side"), new UiRect { AnchorMax = new Vector2(0, 1), OffsetMin = new Vector2(72, 0), OffsetMax = new Vector2(472, 0), Pivot = new Vector2(0, 0.5f) }, new UiPanel(Night));
        screen.AddChild(side);
        side.AddChild(world.CreateEntity(new Name("Title"), UiRect.TopCenter(new Vector2(0, 110), new Vector2(360, 90)), new UiText(context.App.Config.Name, 64f) { Color = Warm }));
        var column = Column(context, UiRect.TopCenter(new Vector2(0, 260), new Vector2(300, 300)));
        side.AddChild(column);
        column.AddChild(Menu(context, "New Game", MenuAction.StartGame));
        column.AddChild(Menu(context, "Continue", MenuAction.Continue));
        column.AddChild(Menu(context, "Settings", MenuAction.OpenScreen));
        column.AddChild(Menu(context, "Quit", MenuAction.QuitGame));
        return screen;
    }

    private static Entity PauseMenu(EditorContext context, Vector3 at)
    {
        var world = context.App.World;
        var screen = Screen(context, "Pause Menu", 200, new MenuScreen { Opens = ScreenOpens.OnPause }, Dim);
        var box = world.CreateEntity(new Name("Box"), UiRect.Center(new Vector2(380, 380)), new UiPanel(Night));
        screen.AddChild(box);
        box.AddChild(world.CreateEntity(new Name("Title"), UiRect.TopCenter(new Vector2(0, 24), new Vector2(320, 60)), new UiText("Paused", 40f) { Color = Warm }));
        var column = Column(context, UiRect.TopCenter(new Vector2(0, 108), new Vector2(300, 240)));
        box.AddChild(column);
        column.AddChild(Menu(context, "Resume", MenuAction.Resume));
        column.AddChild(Menu(context, "Save", MenuAction.Save));
        column.AddChild(Menu(context, "Settings", MenuAction.OpenScreen));
        column.AddChild(Menu(context, "Quit to Menu", MenuAction.QuitToMenu));
        return screen;
    }

    private static Entity Settings(EditorContext context, Vector3 at)
    {
        var world = context.App.World;
        var screen = Screen(context, "Settings", 210, new MenuScreen(), Dim);
        var panel = SettingsMenuLayout.Create(world);
        panel.Set(new Name("Settings Panel"));
        panel.Add(new SettingsPanel());
        screen.AddChild(panel);
        if (Named(panel, "apply") is { IsAlive: true } apply)
        {
            var back = Button(context, "Back", UiRect.Sized(new Vector2(150, 36)), "Back", 20f);
            back.Add(new UiLayoutElement { PreferredSize = new Vector2(150, 36) });
            back.Add(new MenuButton(MenuAction.Back));
            apply.Parent.AddChild(back);
        }
        // The Settings buttons that were waiting for it.
        foreach (var button in StartingPoints.Find<MenuButton>(world))
            if (button.Get<MenuButton>() is { Does: MenuAction.OpenScreen } does && !does.Screen.IsAlive && button.Has<Authored>()) context.SetComponent(button, does with { Screen = screen });
        return screen;
    }

    /// <summary>A canvas over everything, hidden until its moment.</summary>
    private static Entity Screen(EditorContext context, string name, int order, MenuScreen opens, Color behind)
    {
        var screen = context.App.World.CreateEntity(new Name(name), new UiCanvas { SortOrder = order, Mode = UiScaleMode.Fit }, new UiPanel(behind), opens);
        screen.AddTag<UiHidden>();
        return screen;
    }

    private static Entity Column(EditorContext context, UiRect rect) =>
        context.App.World.CreateEntity(new Name("Buttons"), rect, new UiStack(UiAxis.Vertical, 12, UiAlignment.Start));

    private static Entity Menu(EditorContext context, string label, MenuAction does)
    {
        var button = Button(context, label, UiRect.Sized(new Vector2(300, 50)), label);
        var menu = new MenuButton(does);
        if (does == MenuAction.OpenScreen)
            menu.Screen = StartingPoints.Find<SettingsPanel>(context.App.World) is { Count: > 0 } panels ? panels[0].Parent : default;
        button.Add(menu);
        return button;
    }

    private static Entity Button(EditorContext context, string name, UiRect rect, string label, float size = 24f) =>
        context.App.World.CreateEntity(new Name(name), rect, new UiButton(), new UiText(label, size));

    private static Entity Named(Entity root, string name)
    {
        foreach (var child in root.Children)
        {
            if (child.TryGet<Name>(out var n) && n.Value == name) return child;
            if (Named(child, name) is { IsAlive: true } deeper) return deeper;
        }
        return default;
    }
}

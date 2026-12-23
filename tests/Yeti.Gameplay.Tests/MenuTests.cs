using System.Numerics;
using Xunit;
using Yeti.Backend;
using Yeti.Client;
using Yeti.Input;
using Yeti.Menus;
using Yeti.Persistence;
using Yeti.UI;

namespace Yeti.Gameplay.Tests;

/// <summary>Menus and HUDs, on a client without a window.</summary>
public class MenuTests
{
    private static World3D WithMenus() => new(also: static app =>
    {
        app.AddPlugin(new ClientPlugin(new WindowConfig { Width = 1280, Height = 720, Backend = new NullBackend() }));
        app.AddPlugin(new GameplayClientPlugin());
        app.AddPlugin(new MenusPlugin(new MenusConfig { Fade = 0f }));
    });

    private static (Entity Screen, Entity Button) Screen(World3D w, ScreenOpens opens, bool stopsTime, MenuAction does)
    {
        var screen = w.World.CreateEntity(new UiCanvas(), new MenuScreen { Opens = opens, StopsTime = stopsTime });
        screen.AddTag<UiHidden>();
        var button = w.World.CreateEntity(UiRect.Center(new Vector2(200, 50)), new UiButton(), new UiText("Go"), new MenuButton(does));
        screen.AddChild(button);
        return (screen, button);
    }

    private static void Press(World3D w, Entity button)
    {
        w.App.Get<UiFocus>().Focus(button);
        w.App.Input.Tap(Key.Enter);
        w.App.Step(3);
    }

    [Fact]
    public void The_pause_menu_stops_time_and_players_and_hides_the_hud_until_it_closes()
    {
        using var w = WithMenus();
        var player = w.Player(Vector3.Zero);
        var hud = w.World.CreateEntity(new UiCanvas(), new Hud());
        var (screen, resume) = Screen(w, ScreenOpens.OnPause, stopsTime: true, MenuAction.Resume);
        w.App.Step(2);
        Assert.True(screen.HasTag<UiHidden>());

        w.App.Input.Tap(Key.Escape);
        w.App.Step(3);
        Assert.Equal(screen, w.App.Get<GameMenus>().Current);
        Assert.False(screen.HasTag<UiHidden>());
        Assert.True(hud.HasTag<UiHidden>());
        Assert.True(w.App.Time.Paused);
        Assert.True(w.App.Get<PlayerHold>().Holds(player));

        Press(w, resume);
        Assert.False(w.App.Get<GameMenus>().Current.IsAlive);
        Assert.False(w.App.Time.Paused);
        Assert.False(hud.HasTag<UiHidden>());
        Assert.False(w.App.Get<PlayerHold>().HoldsAll);
    }

    [Fact]
    public void The_main_menu_opens_by_itself_the_world_goes_on_and_its_settings_do_not_stop_it()
    {
        using var w = WithMenus();
        w.Player(Vector3.Zero);
        var (settings, back) = Screen(w, ScreenOpens.WhenAsked, stopsTime: true, MenuAction.Back);
        var (main, open) = Screen(w, ScreenOpens.AtStart, stopsTime: false, MenuAction.OpenScreen);
        open.Get<MenuButton>().Screen = settings;
        w.App.Step(2);
        Assert.Equal(main, w.App.Get<GameMenus>().Current);
        Assert.False(w.App.Time.Paused);
        w.App.Input.Tap(Key.Escape); // there is nothing behind it
        w.App.Step(2);
        Assert.Equal(main, w.App.Get<GameMenus>().Current);

        Press(w, open);
        Assert.Equal(settings, w.App.Get<GameMenus>().Current);
        Assert.True(main.HasTag<UiHidden>());
        Assert.False(w.App.Time.Paused);
        Press(w, back);
        Assert.Equal(main, w.App.Get<GameMenus>().Current);
    }

    [Fact]
    public void Continue_is_grey_without_a_save_and_quit_can_be_refused()
    {
        using var w = WithMenus();
        w.Player(Vector3.Zero);
        var (_, button) = Screen(w, ScreenOpens.AtStart, stopsTime: false, MenuAction.Continue);
        w.App.Step(3);
        Assert.False(button.Get<UiButton>().Interactable);
        w.App.Get<SaveGames>().Save("game", new SavedGame { Level = "x" });
        w.App.Step();
        Assert.True(button.Get<UiButton>().Interactable);

        button.Get<MenuButton>().Does = MenuAction.QuitGame;
        var asked = 0;
        w.App.App.ExitRequested = () => ++asked == 1; // stay, the first time
        Press(w, button);
        Assert.True(w.App.App.IsRunning);
        w.App.App.RequestExit();
        Assert.False(w.App.App.IsRunning);
    }

    [Fact]
    public void Every_press_is_announced()
    {
        using var w = WithMenus();
        w.Player(Vector3.Zero);
        var (screen, button) = Screen(w, ScreenOpens.AtStart, stopsTime: false, MenuAction.Nothing);
        w.App.Step(2);
        w.App.Get<UiFocus>().Focus(button);
        w.App.Input.Tap(Key.Enter);
        ButtonPressed? chosen = null;
        for (var i = 0; i < 4; i++)
        {
            w.App.Step();
            foreach (var e in w.Events.Frame<ButtonPressed>()) chosen = e;
        }
        Assert.Equal(new ButtonPressed(button, screen), chosen);
    }

    [Fact]
    public void The_hud_shows_health_items_and_the_first_line_that_fits()
    {
        using var w = WithMenus();
        var player = w.Player(Vector3.Zero);
        player.Add(new Health(100));
        var said = "";
        w.App.Get<GameConditions>().Test = c => c == said;
        var hud = w.World.CreateEntity(new UiCanvas(), new Hud());
        var gauge = w.World.CreateEntity(UiRect.Stretch(), new UiPanel(Color.Green), new HealthGauge());
        var slots = w.World.CreateEntity(UiRect.Center(new Vector2(100, 100)), new UiSlotGrid(2, 1, 40), new ItemSlots { Items = [new ItemLook { Item = "coin" }, new ItemLook { Item = "gear" }] });
        var line = w.World.CreateEntity(UiRect.Center(new Vector2(100, 100)), new UiText(""),
            new ConditionalText { Lines = [new TextWhen { When = "done" }, new TextWhen { When = "looking", Text = "Find it" }, new TextWhen { Text = "Ask around" }] });
        foreach (var e in (Entity[])[gauge, slots, line]) hud.AddChild(e);
        w.App.Step(3);
        Assert.Equal(1f, gauge.Get<UiRect>().AnchorMax.X, 3);
        Assert.True(slots.HasTag<UiHidden>());
        Assert.Equal("Ask around", line.Get<UiText>().Text);

        player.Get<Inventory>().Add("gear", 2);
        player.Get<Health>().Current = 20f;
        said = "looking";
        w.App.Step(120);
        Assert.InRange(gauge.Get<UiRect>().AnchorMax.X, 0.19f, 0.21f);
        Assert.Equal(new HealthGauge().LowColor, gauge.Get<UiPanel>().Color);
        Assert.False(slots.HasTag<UiHidden>());
        Assert.True(w.App.Get<UiSlotGrids>().TryGetSource(slots, out var source) && source is UiSlotGridData data && data.IsFilled(0) && data.Get(0).Count == 2 && !data.IsFilled(1));
        Assert.Equal("Find it", line.Get<UiText>().Text);
        said = "done";
        w.App.Step(2);
        Assert.True(line.HasTag<UiHidden>());
    }
}

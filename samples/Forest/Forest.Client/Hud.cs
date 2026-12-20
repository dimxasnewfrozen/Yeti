using System.Numerics;
using Forest;
using Yeti;
using Yeti.Atmosphere;
using Yeti.Dialogue;
using Yeti.Graphics;
using Yeti.Input;
using Yeti.Interaction;
using Yeti.Localization;
using Yeti.Transforms;
using Yeti.UI;

/// <summary>
/// The game's UI, all of it ordinary UI entities and every string from the string tables (English and German; L
/// switches): a HUD (health, quest tracker, time of day, controls), a world-space "E: Talk" prompt over what E would
/// use, a nameplate and health bar over each enemy, floating damage numbers, an inventory grid (I), a pause menu (Esc)
/// with save, load and language, and short toasts.
/// </summary>
internal static class Hud
{
    public static void Add(App app, ClientState state)
    {
        var ui = new HudState();
        app.Resources.Insert(ui);
        var floating = app.Resources.Get<FloatingText>();
        floating.CanvasOrder = 1; // over the nameplates (order 0), under the HUD
        app.OnStartup(a => ui.Build(a));
        var actions = app.Resources.Get<InputActions>();
        var keys = new HudKeys(actions.Button("forest.inventory").Bind(Key.I).Bind(GamepadButton.MiddleLeft),
            actions.Button("forest.menu").Bind(Key.Escape).Bind(GamepadButton.MiddleRight),
            actions.Button("forest.language").Bind(Key.L));
        app.AddSystem(Phase.Update, new HudSystem(app.Resources.Get<ForestGame>(), state, ui, keys), SystemOrder.Late + 40);
    }
}

internal sealed record HudKeys(InputAction Inventory, InputAction Menu, InputAction Language);

/// <summary>The UI's entities and the game-side data behind them.</summary>
internal sealed class HudState
{
    public Entity Hud, HealthFill, Quest, Clock, Help, Toast, Prompt, PromptText, Plates;
    public Entity InventoryPanel, Grid, MenuRoot, MenuBox, Resume, Save, Load, Settings, Language, Quit, MenuStatus;
    public Entity SettingsRoot, SettingsBack;
    public Yeti.UI.Settings.SettingsMenuBinder? SettingsBinder;
    public UiSlotGridData Bag = null!;
    public Texture GearIcon, BoltsIcon;

    public readonly FloatingTextStyle Damage = new() { Color = new Color(255, 230, 120), Size = 28 };
    public readonly FloatingTextStyle Critical = new() { Color = new Color(255, 90, 60), Size = 42, PopScale = 1.8f, PopTime = 0.18f, Duration = 1.2f };
    public readonly FloatingTextStyle Hurt = new() { Color = new Color(255, 120, 120), Size = 24, Prefix = "-" };

    public void Build(App app)
    {
        var world = app.World;
        var textures = app.Resources.Get<Textures>();
        GearIcon = Icons.Gear(textures);
        BoltsIcon = Icons.Bolts(textures);
        app.Resources.Get<RichText>().SetIcon("gear", GearIcon); // <icon=gear> in R-7's lines
        var dark = new Color(12, 14, 20, 200);

        // The HUD: health and quest top-left, the clock top-right, the controls bottom-left, toasts top-center.
        Hud = world.CreateEntity(new UiCanvas { SortOrder = 10 });
        var panel = world.CreateEntity(UiRect.TopLeft(new Vector2(16, 16), new Vector2(430, 96)), new UiPanel(dark));
        var label = world.CreateEntity(UiRect.TopLeft(new Vector2(12, 8), new Vector2(120, 22)), new UiText("", 18, TextAlign.Left) { Key = "hud.health", Color = new Color(200, 205, 215) });
        var back = world.CreateEntity(UiRect.TopLeft(new Vector2(96, 10), new Vector2(320, 18)), new UiPanel(new Color(40, 20, 20, 230)));
        HealthFill = world.CreateEntity(new UiRect { AnchorMin = Vector2.Zero, AnchorMax = Vector2.One, OffsetMin = new Vector2(2), OffsetMax = new Vector2(-2) },
            new UiPanel(new Color(90, 220, 110)));
        back.AddChild(HealthFill);
        Quest = world.CreateEntity(UiRect.TopLeft(new Vector2(12, 38), new Vector2(406, 52)), new UiText("", 19, TextAlign.TopLeft) { Markup = true, Wrap = true, Key = "hud.quest.none" });
        foreach (var child in new[] { label, back, Quest }) panel.AddChild(child);
        Clock = world.CreateEntity(UiRect.TopRight(new Vector2(-16, 16), new Vector2(150, 40)), new UiPanel(dark), new UiText("", 24));
        Help = world.CreateEntity(UiRect.BottomLeft(new Vector2(12, -8), new Vector2(1000, 22)), new UiText("", 16, TextAlign.Left) { Key = "hud.help", Color = new Color(220, 225, 235, 200) });
        Toast = world.CreateEntity(UiRect.TopCenter(new Vector2(0, 120), new Vector2(700, 40)), new UiText("", 26) { Markup = true, Color = Color.White });
        foreach (var child in new[] { panel, Clock, Help, Toast }) Hud.AddChild(child);

        // The interaction prompt: anchored over what E would use (the anchor's target changes as the player moves).
        var prompts = world.CreateEntity(new UiCanvas { SortOrder = 5 });
        Prompt = world.CreateEntity(UiRect.BottomCenter(Vector2.Zero, new Vector2(170, 36)), new UiWorldAnchor(Vector3.Zero) { ReferenceDistance = 6, MinScale = 0.7f, MaxScale = 1.1f },
            new UiPanel(new Color(10, 12, 18, 210)));
        PromptText = world.CreateEntity(UiRect.Stretch(), new UiText("", 20) { Markup = true });
        Prompt.AddChild(PromptText);
        prompts.AddChild(Prompt);
        Prompt.AddTag<UiHidden>();

        Plates = world.CreateEntity(new UiCanvas { SortOrder = 0 });

        // The inventory (I): a 5 × 2 grid of slots.
        var inventory = world.CreateEntity(new UiCanvas { SortOrder = 20 });
        var grid = new UiSlotGrid(5, 2, slotSize: 64, spacing: 8);
        InventoryPanel = world.CreateEntity(UiRect.Center(grid.Size + new Vector2(32, 76), new Vector2(0, -40)), new UiPanel(new Color(14, 16, 22, 240)));
        var title = world.CreateEntity(UiRect.TopLeft(new Vector2(16, 12), new Vector2(grid.Size.X, 28)), new UiText("", 22, TextAlign.Left) { Key = "inventory.title", Markup = true });
        Grid = world.CreateEntity(UiRect.TopLeft(new Vector2(16, 52), grid.Size), grid);
        InventoryPanel.AddChild(title);
        InventoryPanel.AddChild(Grid);
        inventory.AddChild(InventoryPanel);
        InventoryPanel.AddTag<UiHidden>();
        Bag = new UiSlotGridData(grid.SlotCount);
        app.Resources.Get<UiSlotGrids>().SetSource(Grid, Bag);

        // The pause menu (Esc).
        var menu = world.CreateEntity(new UiCanvas { SortOrder = 40 });
        MenuRoot = world.CreateEntity(UiRect.Stretch(), new UiPanel(new Color(0, 0, 0, 140)));
        var box = MenuBox = world.CreateEntity(UiRect.Center(new Vector2(320, 432)), new UiPanel(new Color(16, 18, 26, 245)));
        var heading = world.CreateEntity(UiRect.TopCenter(new Vector2(0, 16), new Vector2(280, 40)), new UiText("", 32) { Key = "menu.title" });
        box.AddChild(heading);
        Entity Button(string key, float y)
        {
            var b = world.CreateEntity(UiRect.TopCenter(new Vector2(0, y), new Vector2(240, 44)), new UiButton(), new UiText("", 24) { Key = key });
            box.AddChild(b);
            return b;
        }
        Resume = Button("menu.resume", 70);
        Save = Button("menu.save", 122);
        Load = Button("menu.load", 174);
        Settings = Button("menu.settings", 226); // M21: graphics, audio and controls
        Language = Button("menu.language", 278);
        Quit = Button("menu.quit", 330);
        MenuStatus = world.CreateEntity(UiRect.TopCenter(new Vector2(0, 384), new Vector2(280, 30)), new UiText("", 20) { Color = new Color(170, 230, 170) });
        box.AddChild(MenuStatus);
        MenuRoot.AddChild(box);
        menu.AddChild(MenuRoot);
        MenuRoot.AddTag<UiHidden>();
        (SettingsRoot, SettingsBack, SettingsBinder) = SettingsScreen.Build(app, menu);
        foreach (var root in new[] { Hud, prompts, Plates, inventory, menu }) root.AddTag<Yeti.Scenes.Persistent>();
    }
}

/// <summary>Keeps the UI in step with the game: health, quest, clock, prompt, plates, numbers, inventory, menu, toasts.</summary>
internal sealed class HudSystem(ForestGame game, ClientState state, HudState ui, HudKeys keys) : GameSystem
{
    private readonly Dictionary<Entity, (Entity Plate, Entity Fill)> _plates = [];
    private readonly List<Entity> _gone = [];
    private int _stage = -1, _minutes = -1, _inventory = -1, _locale = -1;
    private bool _settingsShown;
    private float _health = -1, _toastLeft;
    private long _seen;

    protected override void OnUpdate()
    {
        if (!ui.Hud.IsAlive) return;
        var loc = Resources.Get<Localizer>();
        var vars = Resources.Get<DialogueRunner>().Variables;
        var events = Resources.Get<UiEvents>();

        // Health.
        if (game.Player.IsAlive && game.Player.Get<Health>() is var health && health.Fraction != _health)
        {
            _health = health.Fraction;
            ui.HealthFill.Get<UiRect>().AnchorMax.X = _health;
            ui.HealthFill.Get<UiPanel>().Color = _health > 0.35f ? new Color(90, 220, 110) : new Color(230, 80, 60);
        }

        // Quest tracker, and a toast when it moves on.
        var stage = Quest.Stage(vars);
        if (stage != _stage)
        {
            if (_stage >= 0 && stage == 2) ShowToast(loc.Get("toast.picked"));
            _stage = stage;
            ui.Quest.Get<UiText>().Key = stage switch { 0 => "hud.quest.none", 1 => "hud.quest.find", 2 => "hud.quest.return", _ => "hud.quest.done" };
        }

        // The clock.
        foreach (var chunk in World.Query<TimeOfDay>().Chunks)
            if (chunk.Length > 0 && (int)(chunk.Span1[0].Hours * 60) is var minutes && (minutes != _minutes || loc.Version != _locale))
            {
                _minutes = minutes;
                ui.Clock.Get<UiText>().Text = loc.Get("hud.time", minutes / 60, minutes % 60);
            }

        // The prompt over what E would use.
        var finder = Resources.Get<InteractionFinder>();
        var target = default(Entity);
        var interactable = default(Interactable);
        if (game.Talk == null && !state.MenuOpen && game.Player.IsAlive && finder.TryFind(game.Player, out target, out interactable))
        {
            ref var anchor = ref ui.Prompt.Get<UiWorldAnchor>();
            anchor.Target = target;
            var world = target.ComputeWorldMatrix();
            anchor.WorldOffset = Vector3.Transform(interactable.Offset, world) - world.Translation + new Vector3(0, 0.5f, 0);
            ui.PromptText.Get<UiText>().Key = interactable.Prompt;
            ui.Prompt.RemoveTag<UiHidden>();
        }
        else if (!ui.Prompt.HasTag<UiHidden>()) ui.Prompt.AddTag<UiHidden>();

        // A conversation the game started (Forest.Shared, headless) shows in the default dialogue box.
        var box = Resources.Get<DialogueBox>();
        if (game.Talk is { IsActive: true } talk && box.Session != talk) box.Show(talk);

        Nameplates();
        DamageNumbers(loc);
        Inventory(loc);
        Menu(loc, events);

        if (keys.Language.WasPressed && !state.MenuOpen) ToggleLanguage(loc);
        _locale = loc.Version;

        _toastLeft -= (float)App.Time.RealDelta;
        if (_toastLeft <= 0f && ui.Toast.Get<UiText>().Text is { Length: > 0 }) ui.Toast.Get<UiText>().Text = "";
    }

    private void ShowToast(string text)
    {
        ui.Toast.Get<UiText>().Text = text;
        _toastLeft = 3f;
    }

    private static void ToggleLanguage(Localizer loc) => loc.SetLocale(loc.Locale == "de" ? "en" : "de");

    /// <summary>A nameplate (name and health bar) over each standing enemy; gone once it is defeated.</summary>
    private void Nameplates()
    {
        _gone.Clear();
        foreach (var chunk in World.Query<Forest.Enemy, Health>().Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                var enemy = chunk.Entities[i];
                if (_plates.TryGetValue(enemy, out var plate)) plate.Fill.Get<UiRect>().AnchorMax.X = chunk.Span2[i].Fraction;
                else if (!enemy.HasTag<Defeated>()) _gone.Add(enemy); // new: made below, outside the query loop
            }
        foreach (var enemy in _gone) _plates[enemy] = CreatePlate(enemy);
        _gone.Clear();
        foreach (var (enemy, plate) in _plates)
            if (!enemy.IsAlive || enemy.HasTag<Defeated>())
            {
                plate.Plate.DeleteTree();
                _gone.Add(enemy);
            }
        foreach (var enemy in _gone) _plates.Remove(enemy);
    }

    private (Entity, Entity) CreatePlate(Entity enemy)
    {
        var w = World;
        var plate = w.CreateEntity(UiRect.BottomCenter(Vector2.Zero, new Vector2(150, 36)),
            new UiWorldAnchor(enemy, new Vector3(0, 2.35f, 0)) { ReferenceDistance = 12, MinScale = 0.5f, MaxScale = 1.2f, FadeStart = 30, FadeEnd = 45, TestOcclusion = false });
        var name = w.CreateEntity(UiRect.StretchHorizontal(20), new UiText("", 18) { Key = "enemy.name", Color = new Color(255, 215, 200) });
        var back = w.CreateEntity(UiRect.StretchHorizontal(10, 22), new UiPanel(new Color(20, 20, 24, 220)));
        var fill = w.CreateEntity(new UiRect { AnchorMin = Vector2.Zero, AnchorMax = Vector2.One, OffsetMin = new Vector2(1), OffsetMax = new Vector2(-1) },
            new UiPanel(new Color(230, 80, 60)));
        back.AddChild(fill);
        plate.AddChild(name);
        plate.AddChild(back);
        ui.Plates.AddChild(plate);
        return (plate, fill);
    }

    /// <summary>A number over every landed hit: yellow on enemies (big and red when critical), red on the player.</summary>
    private void DamageNumbers(Localizer loc)
    {
        var floating = Resources.Get<FloatingText>();
        var feed = Resources.Get<CombatFeed>();
        for (; _seen < feed.Count; _seen++)
        {
            if (!feed.TryGet(_seen, out var hit)) continue;
            var style = hit.Victim == game.Player ? ui.Hurt : hit.Critical ? ui.Critical : ui.Damage;
            floating.Spawn(hit.Point + new Vector3(0, 0.6f, 0), (int)hit.Damage, style);
            if (hit.Killed && hit.Victim.IsAlive && hit.Victim.Has<Forest.Enemy>()) ShowToast(loc.Get("toast.defeated"));
        }
    }

    /// <summary>I opens the grid; it shows <see cref="ForestGame.Inventory"/>, and drags swap slots (the game's rule).</summary>
    private void Inventory(Localizer loc)
    {
        if (keys.Inventory.WasPressed && !state.MenuOpen) state.InventoryOpen = !state.InventoryOpen;
        if (state.InventoryOpen == ui.InventoryPanel.HasTag<UiHidden>()) // the flag changed (the key, or the smoke flow)
        {
            if (state.InventoryOpen) ui.InventoryPanel.RemoveTag<UiHidden>();
            else ui.InventoryPanel.AddTag<UiHidden>();
        }
        if (game.InventoryVersion != _inventory || loc.Version != _locale)
        {
            _inventory = game.InventoryVersion;
            for (var i = 0; i < ui.Bag.SlotCount; i++) ui.Bag.Clear(i);
            var slot = 0;
            foreach (var group in game.Inventory.GroupBy(id => id))
            {
                if (slot >= ui.Bag.SlotCount) break;
                var icon = group.Key == Quest.GearItem ? ui.GearIcon : ui.BoltsIcon;
                var count = group.Key == Quest.RewardItem ? 5 * group.Count() : group.Count();
                ui.Bag.Set(slot++, new UiSlotContent(icon, count > 1 ? count : 0, loc.Get("item." + group.Key)));
            }
        }
        foreach (var e in Resources.Get<UiSlotGrids>().Events)
            if (e.Kind == UiSlotEventKind.Drop && e.Grid == ui.Grid && e.TargetGrid == ui.Grid && e.TargetSlot >= 0) ui.Bag.Swap(e.Slot, e.TargetSlot);
    }

    /// <summary>Esc pauses (<see cref="Time.Paused"/>: the fixed step stops, UI keeps working) and shows the menu.</summary>
    private void Menu(Localizer loc, UiEvents events)
    {
        if (state.Options.Settings && !_settingsShown && ui.SettingsRoot.IsAlive)
        {
            // --settings: open the pause menu and its Settings screen once, as Esc and the Settings button do.
            _settingsShown = true;
            SetMenu(true);
            ShowSettings(true);
        }
        if (ui.SettingsRoot.IsAlive && !ui.SettingsRoot.HasTag<UiHidden>())
        {
            // The settings screen: Esc or Back returns to the pause menu (Esc while a binding listens is the rebinder's).
            if (keys.Menu.WasPressed || events.WasClicked(ui.SettingsBack)) ShowSettings(false);
            return;
        }
        if (keys.Menu.WasPressed && !Resources.Get<DialogueBox>().IsOpen) SetMenu(!state.MenuOpen);
        if (!state.MenuOpen) return;
        if (events.WasClicked(ui.Resume)) SetMenu(false);
        else if (events.WasClicked(ui.Settings)) ShowSettings(true);
        else if (events.WasClicked(ui.Save)) ui.MenuStatus.Get<UiText>().Text = ForestSaves.Save(App) ? loc.Get("menu.saved") : "";
        else if (events.WasClicked(ui.Load))
        {
            var loaded = ForestSaves.Load(App);
            ui.MenuStatus.Get<UiText>().Text = loc.Get(loaded ? "menu.loaded" : "menu.nosave");
            if (loaded) SetMenu(false);
        }
        else if (events.WasClicked(ui.Language)) ToggleLanguage(loc);
        else if (events.WasClicked(ui.Quit)) App.RequestExit();
    }

    private void ShowSettings(bool show)
    {
        if (show)
        {
            ui.SettingsRoot.RemoveTag<UiHidden>();
            ui.MenuBox.AddTag<UiHidden>();
        }
        else
        {
            ui.SettingsBinder?.Cancel();
            ui.SettingsRoot.AddTag<UiHidden>();
            ui.MenuBox.RemoveTag<UiHidden>();
        }
    }

    private void SetMenu(bool open)
    {
        state.MenuOpen = open;
        App.Time.Paused = open;
        if (open)
        {
            ui.MenuRoot.RemoveTag<UiHidden>();
            ui.MenuStatus.Get<UiText>().Text = "";
            ui.Hud.AddTag<UiHidden>(); // the HUD would show around and through the menu's panels
        }
        else
        {
            ui.MenuRoot.AddTag<UiHidden>();
            ui.Hud.RemoveTag<UiHidden>();
        }
    }
}

/// <summary>Procedural 32 × 32 item icons, so the slice needs no image files for them.</summary>
internal static class Icons
{
    public static Texture Gear(Textures textures) => Draw(textures, (u, v) =>
    {
        var r = MathF.Sqrt(u * u + v * v);
        var teeth = 0.78f + 0.14f * MathF.Sign(MathF.Sin(MathF.Atan2(v, u) * 8));
        return r < teeth && r > 0.3f ? Color.Lerp(new Color(255, 200, 50), Color.White, MathF.Max(0, -v) * 0.3f) : Color.Transparent;
    });

    public static Texture Bolts(Textures textures) => Draw(textures, (u, v) =>
    {
        for (var i = 0; i < 3; i++)
        {
            var x = u + 0.45f - i * 0.45f;
            if (MathF.Abs(x) < 0.12f && v > -0.4f && v < 0.75f || MathF.Abs(x) < 0.24f && v > -0.6f && v < -0.35f)
                return Color.Lerp(new Color(170, 178, 190), Color.White, MathF.Max(0, -v) * 0.4f);
        }
        return Color.Transparent;
    });

    private static Texture Draw(Textures textures, Func<float, float, Color> shade)
    {
        const int size = 32;
        var pixels = new Color[size * size];
        for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++)
                pixels[y * size + x] = shade((x + 0.5f) / size * 2 - 1, (y + 0.5f) / size * 2 - 1);
        return textures.Create(size, size, pixels);
    }
}

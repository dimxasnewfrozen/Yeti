using System.Numerics;
using Sandbox3D;
using Yeti;
using Yeti.Graphics;
using Yeti.Input;
using Yeti.Localization;
using Yeti.Physics3D;
using Yeti.UI;

/// <summary>
/// M18 phase B UI building blocks, with <c>--ui-demo</c>:
/// <list type="bullet">
/// <item>A nameplate and health bar over every walking robot (<see cref="UiWorldAnchor"/>: distance scaling and fading,
/// drawn far to near), and a goal marker that clamps to the screen edge as an off-screen indicator.</item>
/// <item>Shooting a robot (left click) shows a floating damage number (<see cref="FloatingText"/>; one in five is a
/// critical hit in a bigger style) and lowers its health.</item>
/// <item>A 6×4 inventory and a 4-slot hotbar (<see cref="UiSlotGrid"/>): drag items between slots and grids with the
/// mouse, or pick up and place with a gamepad; rich-text tooltips with inline icons.</item>
/// <item>A locale toggle (F6, or the button): English / German string tables (<see cref="Localizer"/>); keyed labels
/// switch at once. <c>--locale de</c> starts in German.</item>
/// </list>
/// With <c>--smoke</c> it also hits a robot every half second, so the screenshot shows numbers.
/// </summary>
internal static class UiDemo
{
    public static void Add(App app, string[] args)
    {
        if (!args.Contains("--ui-demo")) return;
        var at = Array.IndexOf(args, "--locale");
        var locale = at >= 0 && at + 1 < args.Length ? args[at + 1] : "en";
        app.AddPlugin(new LocalizationPlugin(new LocalizationConfig { Locale = locale }));
        var localizer = app.Resources.Get<Localizer>();
        localizer.AddTable(new StringTable("en")
            .Set("demo.robot", "Robot")
            .Set("demo.inventory", "<b>Inventory</b>  <color=#9aa>drag, hover <icon=coin></color>")
            .Set("demo.hotbar", "Hotbar")
            .Set("demo.goal", "<color=#6f6>Goal</color>")
            .Set("demo.locale", "Deutsch (F6)")
            .Set("item.sword", "<b>Iron sword</b>\nDamage <color=gold>12</color>\nWorth 40 <icon=coin>")
            .Set("item.potion", "<b>Healing potion</b>\nRestores <color=#6f6>25</color> health\n<i>Stacks to 10</i>")
            .Set("item.gem", "<b>Blue gem</b>\nWorth 250 <icon=coin>")
            .Set("item.shield", "<b>Tower shield</b> <color=#aaa>(2×2)</color>\nArmor <color=gold>30</color>"));
        localizer.AddTable(new StringTable("de")
            .Set("demo.robot", "Roboter")
            .Set("demo.inventory", "<b>Inventar</b>  <color=#9aa>ziehen, zeigen <icon=coin></color>")
            .Set("demo.hotbar", "Schnellleiste")
            .Set("demo.goal", "<color=#6f6>Ziel</color>")
            .Set("demo.locale", "English (F6)")
            .Set("item.sword", "<b>Eisenschwert</b>\nSchaden <color=gold>12</color>\nWert 40 <icon=coin>")
            .Set("item.potion", "<b>Heiltrank</b>\nHeilt <color=#6f6>25</color> Leben\n<i>Bis zu 10 stapelbar</i>")
            .Set("item.gem", "<b>Blauer Edelstein</b>\nWert 250 <icon=coin>")
            .Set("item.shield", "<b>Turmschild</b> <color=#aaa>(2×2)</color>\nRüstung <color=gold>30</color>"));

        var demo = app.Resources.Insert(new UiDemoState { AutoHit = args.Contains("--smoke") });
        app.Resources.Get<FloatingText>().CanvasOrder = 1; // numbers over the nameplates (order 0), under the inventory (1)
        app.OnStartup(a => Build(a, demo));
        var shoot = app.Resources.Get<InputActions>().Get("shoot");
        app.AddSystem(Phase.Update, new NameplateSystem(demo));
        app.AddSystem(Phase.Update, new HitSystem(demo, shoot, app.Resources.Get<InputDevices>(), app.Resources.Get<Cameras>(),
            app.Resources.Get<PhysicsWorld3D>(), app.Resources.Get<FloatingText>()));
        app.AddSystem(Phase.Update, new InventorySystem(demo, app.Resources.Get<UiSlotGrids>(), app.Resources.Get<UiEvents>(), localizer,
            app.Resources.Get<InputDevices>()));
    }

    private static void Build(App app, UiDemoState demo)
    {
        var world = app.World;
        var textures = app.Resources.Get<Textures>();
        var rich = app.Resources.Get<RichText>();
        demo.Sword = Icon(textures, new Color(200, 205, 215), IconShape.Blade);
        demo.Potion = Icon(textures, new Color(220, 60, 80), IconShape.Round);
        demo.Gem = Icon(textures, new Color(70, 150, 255), IconShape.Diamond);
        demo.Shield = Icon(textures, new Color(160, 120, 70), IconShape.Square);
        rich.SetIcon("coin", Icon(textures, new Color(255, 200, 40), IconShape.Round));

        // Nameplates live on their own canvas, below the inventory.
        demo.Plates = world.CreateEntity(new UiCanvas { SortOrder = 0 });
        var goal = world.CreateEntity(UiRect.BottomCenter(Vector2.Zero, new Vector2(120, 26)),
            new UiWorldAnchor(SandboxPlugin.GoalCenter + new Vector3(0, 1.5f, 0)) { Edge = UiEdgeMode.Clamp, EdgeMargin = 40 });
        var goalLabel = world.CreateEntity(UiRect.Stretch(), new UiText("", 20) { Key = "demo.goal", Markup = true, Color = Color.White },
            new UiAnchorPart(UiAnchorShow.OnScreen));
        var goalArrow = world.CreateEntity(UiRect.Stretch(), new UiPanel(new Color(20, 60, 30, 200)),
            new UiText("", 18) { Key = "demo.goal", Markup = true, Color = Color.White }, new UiAnchorPart(UiAnchorShow.OffScreen));
        goal.AddChild(goalLabel);
        goal.AddChild(goalArrow);
        demo.Plates.AddChild(goal);

        // The inventory: a 6×4 grid with a title, a 4-slot hotbar, and the locale button.
        var ui = world.CreateEntity(new UiCanvas { SortOrder = 1 });
        var grid = new UiSlotGrid(6, 4, slotSize: 56, spacing: 6) { MultiCell = true };
        var hotbar = new UiSlotGrid(4, 1, slotSize: 56, spacing: 6);
        var panelSize = grid.Size + new Vector2(24, 64 + 56 + 40);
        var panel = world.CreateEntity(UiRect.TopRight(new Vector2(-16, 72), panelSize), new UiPanel(new Color(14, 16, 22, 240)));
        var title = world.CreateEntity(UiRect.TopLeft(new Vector2(12, 10), new Vector2(grid.Size.X, 24)),
            new UiText("", 20, TextAlign.Left) { Key = "demo.inventory", Markup = true });
        demo.Inventory = world.CreateEntity(UiRect.TopLeft(new Vector2(12, 44), grid.Size), grid);
        var hotbarTitle = world.CreateEntity(UiRect.TopLeft(new Vector2(12, 52 + grid.Size.Y), new Vector2(200, 22)),
            new UiText("", 18, TextAlign.Left) { Key = "demo.hotbar", Color = new Color(170, 175, 185) });
        demo.Hotbar = world.CreateEntity(UiRect.TopLeft(new Vector2(12, 78 + grid.Size.Y), hotbar.Size), hotbar);
        demo.LocaleButton = world.CreateEntity(UiRect.BottomRight(new Vector2(-12, -10), new Vector2(150, 30)), new UiButton(),
            new UiText("", 18) { Key = "demo.locale" }, new UiTooltip("<b>F6</b> switches the language"));
        foreach (var child in new[] { title, demo.Inventory, hotbarTitle, demo.Hotbar, demo.LocaleButton }) panel.AddChild(child);
        ui.AddChild(panel);

        demo.Bag = new UiSlotGridData(grid.SlotCount);
        demo.Belt = new UiSlotGridData(hotbar.SlotCount);
        var grids = app.Resources.Get<UiSlotGrids>();
        grids.SetSource(demo.Inventory, demo.Bag);
        grids.SetSource(demo.Hotbar, demo.Belt);
        demo.Fill(app.Resources.Get<Localizer>());
    }

    private enum IconShape { Square, Round, Diamond, Blade }

    /// <summary>A 32×32 procedural icon, so the demo needs no image files.</summary>
    private static Texture Icon(Textures textures, Color color, IconShape shape)
    {
        const int size = 32;
        var pixels = new Color[size * size];
        for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++)
            {
                float u = (x + 0.5f) / size * 2 - 1, v = (y + 0.5f) / size * 2 - 1;
                var inside = shape switch
                {
                    IconShape.Round => u * u + v * v < 0.8f,
                    IconShape.Diamond => MathF.Abs(u) + MathF.Abs(v) < 0.9f,
                    IconShape.Blade => MathF.Abs(u + v) < 0.25f && u > -0.85f && u < 0.85f || MathF.Abs(u - v) < 0.12f && MathF.Abs(u + 0.55f) < 0.25f,
                    _ => MathF.Abs(u) < 0.8f && MathF.Abs(v) < 0.85f,
                };
                var edge = shape == IconShape.Round ? u * u + v * v > 0.6f : MathF.Abs(u) > 0.7f || MathF.Abs(v) > 0.75f;
                pixels[y * size + x] = !inside ? Color.Transparent
                    : edge ? Color.Lerp(color, Color.Black, 0.35f)
                    : Color.Lerp(color, Color.White, MathF.Max(0, -v) * 0.35f);
            }
        return textures.Create(size, size, pixels);
    }
}

/// <summary>The demo's own state: icons, grids and their data. Game code, not engine.</summary>
internal sealed class UiDemoState
{
    public bool AutoHit;
    public Entity Plates, Inventory, Hotbar, LocaleButton;
    public Texture Sword, Potion, Gem, Shield;
    public UiSlotGridData Bag = null!, Belt = null!;

    public readonly FloatingTextStyle Damage = new() { Color = new Color(255, 230, 120), Size = 26 };
    public readonly FloatingTextStyle Critical = new()
    {
        Color = new Color(255, 80, 60), Size = 40, PopScale = 1.8f, PopTime = 0.18f, Duration = 1.2f, Velocity = new Vector2(0, -50),
    };

    /// <summary>Puts the starting items in (tooltips come from the current locale).</summary>
    public void Fill(Localizer loc)
    {
        Bag.Set(0, Item(Sword, 1, loc.Get("item.sword")));
        Bag.Set(1, Item(Potion, 7, loc.Get("item.potion")));
        Bag.Set(2, Item(Gem, 3, loc.Get("item.gem")));
        Bag.Set(8, new UiSlotContent(Shield, 0, loc.Get("item.shield")) { Width = 2, Height = 2 });
        Belt.Set(0, Item(Potion, 2, loc.Get("item.potion")));
    }

    private static UiSlotContent Item(Texture icon, int count, string tooltip) => new(icon, count, tooltip);

    /// <summary>Refreshes every item's tooltip after a locale switch (the game owns its item data).</summary>
    public void Relocalize(Localizer loc)
    {
        foreach (var data in new[] { Bag, Belt })
            for (var i = 0; i < data.SlotCount; i++)
            {
                if (!data.IsFilled(i)) continue;
                var c = data.Get(i);
                c.Tooltip = c.Icon == Sword ? loc.Get("item.sword") : c.Icon == Potion ? loc.Get("item.potion")
                    : c.Icon == Gem ? loc.Get("item.gem") : loc.Get("item.shield");
                data.Set(i, c);
            }
    }
}

/// <summary>Health of a robot with a nameplate, and the plate's fill bar.</summary>
internal struct DemoHealth : IComponent
{
    public float Value, Max;
    public Entity Fill;
}

/// <summary>Gives every walker a nameplate: a name and a health bar, anchored 2.1 m above it.</summary>
internal sealed class NameplateSystem(UiDemoState demo) : QuerySystem<Walker>
{
    private readonly List<Entity> _new = [];

    protected override void OnUpdate()
    {
        if (!demo.Plates.IsAlive) return;
        _new.Clear();
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
                if (!chunk.Entities[i].Has<DemoHealth>()) _new.Add(chunk.Entities[i]);
        foreach (var walker in _new)
        {
            var w = World;
            var plate = w.CreateEntity(UiRect.BottomCenter(Vector2.Zero, new Vector2(120, 34)),
                new UiWorldAnchor(walker, new Vector3(0, 2.1f, 0)) { ReferenceDistance = 14, MinScale = 0.45f, MaxScale = 1.2f, FadeStart = 35, FadeEnd = 55 });
            var name = w.CreateEntity(UiRect.StretchHorizontal(20), new UiText("", 18) { Key = "demo.robot", Color = new Color(235, 240, 255) });
            var back = w.CreateEntity(UiRect.StretchHorizontal(10, 22), new UiPanel(new Color(20, 20, 24, 220)));
            var fill = w.CreateEntity(new UiRect { AnchorMin = Vector2.Zero, AnchorMax = Vector2.One, OffsetMin = new Vector2(1), OffsetMax = new Vector2(-1) },
                new UiPanel(new Color(90, 220, 110)));
            back.AddChild(fill);
            plate.AddChild(name);
            plate.AddChild(back);
            demo.Plates.AddChild(plate);
            walker.Add(new DemoHealth { Value = 100, Max = 100, Fill = fill });
        }
    }
}

/// <summary>Left click on a robot (or, with --smoke, a timer) deals damage: a floating number and a shorter health bar.</summary>
internal sealed class HitSystem(UiDemoState demo, InputAction shoot, InputDevices devices, Cameras cameras, PhysicsWorld3D physics, FloatingText floating) : GameSystem
{
    private readonly Random _rng = new(7);
    private readonly List<Entity> _robots = [];
    private Query<DemoHealth, Yeti.Transforms.Transform3D> _query = null!;
    private double _nextAuto = 1.0;

    protected override void OnAttach() => _query = World.Query<DemoHealth, Yeti.Transforms.Transform3D>();

    protected override void OnUpdate()
    {
        if (shoot.WasPressed && cameras.Has3D)
        {
            var (origin, direction) = cameras.ScreenRay(devices.Mouse.Position);
            if (physics.Raycast(origin, direction, 200f, out var hit) && hit.Entity.IsAlive && hit.Entity.Has<DemoHealth>())
                Hit(hit.Entity, hit.Point);
        }
        if (!demo.AutoHit || App.Time.RealElapsed < _nextAuto) return;
        _nextAuto = App.Time.RealElapsed + 0.2;
        _robots.Clear();
        foreach (var chunk in _query.Chunks)
            for (var i = 0; i < chunk.Length; i++) _robots.Add(chunk.Entities[i]);
        if (_robots.Count == 0) return;
        var robot = _robots[_rng.Next(_robots.Count)];
        Hit(robot, robot.Get<Yeti.Transforms.Transform3D>().Position + new Vector3(0, 2.2f, 0));
    }

    private void Hit(Entity target, Vector3 point)
    {
        ref var health = ref target.Get<DemoHealth>();
        var critical = _rng.Next(5) == 0;
        var damage = critical ? _rng.Next(25, 41) : _rng.Next(5, 19);
        floating.Spawn(point + new Vector3(0, 1.0f, 0), damage, critical ? demo.Critical : demo.Damage);
        health.Value -= damage;
        if (health.Value <= 0) health.Value = health.Max; // the demo robots never die
        if (!health.Fill.IsAlive) return;
        var fraction = health.Value / health.Max;
        health.Fill.Get<UiRect>().AnchorMax.X = fraction;
        health.Fill.Get<UiPanel>().Color = fraction > 0.35f ? new Color(90, 220, 110) : new Color(230, 80, 60);
    }
}

/// <summary>
/// The game's side of the inventory: on a drop it swaps the two slots (any grid to any grid; a drop outside the grids
/// does nothing), and F6 or the button switches the locale. The grids only report; this decides.
/// </summary>
internal sealed class InventorySystem(UiDemoState demo, UiSlotGrids grids, UiEvents events, Localizer localizer, InputDevices devices) : GameSystem
{
    private int _version = -1;

    protected override void OnUpdate()
    {
        foreach (var e in grids.Events)
        {
            if (e.Kind != UiSlotEventKind.Drop || !e.TargetGrid.IsAlive || e.TargetSlot < 0) continue;
            var from = Data(e.Grid);
            var to = Data(e.TargetGrid);
            if (from == null || to == null) continue;
            var item = from.Get(e.Slot);
            var big = item.Width > 1 || item.Height > 1;
            if (big ? !Fits(e.TargetGrid, to, e.TargetSlot, item, from == to ? e.Slot : -1)
                    : !Fits(e.TargetGrid, to, e.TargetSlot, item with { Width = 1, Height = 1 }, -1, onlyBig: true))
                continue; // the game's rules: big items need free room, and nothing swaps with a big item
            UiSlotGridData.Swap(from, e.Slot, to, e.TargetSlot);
        }
        if (events.WasClicked(demo.LocaleButton) || devices.WasKeyPressed(Key.F6))
            localizer.SetLocale(localizer.Locale == "de" ? "en" : "de");
        if (_version != localizer.Version)
        {
            _version = localizer.Version;
            demo.Relocalize(localizer);
        }
    }

    private UiSlotGridData? Data(Entity grid) => grid == demo.Inventory ? demo.Bag : grid == demo.Hotbar ? demo.Belt : null;

    /// <summary>A multi-cell item fits where its cells are inside the grid and empty (its own old cells excepted).</summary>
    private static bool Fits(Entity grid, UiSlotGridData data, int slot, UiSlotContent item, int self, bool onlyBig = false)
    {
        var g = grid.Get<UiSlotGrid>();
        if (!g.MultiCell) return onlyBig;
        int col = slot % g.Columns, row = slot / g.Columns;
        if (col + item.Width > g.Columns || row + item.Height > g.Rows) return false;
        for (var i = 0; i < data.SlotCount; i++)
        {
            if (i == self || !data.IsFilled(i)) continue;
            var other = data.Get(i);
            if (onlyBig && other.Width <= 1 && other.Height <= 1) continue;
            int oc = i % g.Columns, or = i / g.Columns;
            if (oc < col + item.Width && col < oc + Math.Max(1, other.Width) && or < row + item.Height && row < or + Math.Max(1, other.Height))
                return false;
        }
        return true;
    }
}

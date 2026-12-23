using System.Numerics;
using Yeti.Audio;
using Yeti.Graphics;
using Yeti.Input;
using Yeti.Interaction;
using Yeti.Localization;
using Yeti.Scenes;
using Yeti.Transforms;
using Yeti.UI;

namespace Yeti.Gameplay;

/// <summary>Marks a canvas as the game's HUD: it hides while a menu is open, or anything else holds all players (<see cref="PlayerHold"/>).</summary>
[SceneName("yeti.gameplay.hud")]
public struct Hud : IComponent
{
    /// <summary>Whether it hides then.</summary>
    public bool HidesInMenus;

    /// <summary>Hides in menus.</summary>
    public Hud() => HidesInMenus = true;
}

/// <summary>
/// Makes a UI element as wide as somebody has health left: put it on the coloured part of a health bar, whose parent is the full
/// bar.
/// </summary>
[SceneName("yeti.gameplay.health-gauge")]
public struct HealthGauge : IComponent
{
    /// <summary>Whose health. Empty: the player's.</summary>
    public Entity Of;

    /// <summary>The colour when little is left.</summary>
    public Color LowColor;

    /// <summary>What counts as little. 30% by default; 0 for never.</summary>
    [Range(0, 100), Unit(FieldUnit.Percent)]
    public float LowBelow;

    /// <summary>The player's, red below 30%.</summary>
    public HealthGauge()
    {
        LowColor = new Color(224, 72, 60);
        LowBelow = 0.3f;
    }
}

/// <summary>What a <see cref="HealthGauge"/> remembers. Added by itself.</summary>
[Transient]
internal struct HealthGaugeState : IComponent
{
    public float Shown;
    public Color Usual;
}

/// <summary>How one item looks in an <see cref="ItemSlots"/>.</summary>
public struct ItemLook
{
    /// <summary>The item, as pickups and conversations call it.</summary>
    public string? Item;

    /// <summary>Its picture.</summary>
    public Texture Icon;

    /// <summary>What it says when the mouse is over it.</summary>
    public string? Tooltip;
}

/// <summary>Shows what somebody carries in the slots of the <see cref="UiSlotGrid"/> on the same element.</summary>
[SceneName("yeti.gameplay.item-slots")]
public struct ItemSlots : IComponent
{
    /// <summary>Whose items. Empty: the player's.</summary>
    public Entity Of;

    /// <summary>The items and their pictures, in the order they are shown. Items that aren't here don't show.</summary>
    public ItemLook[]? Items;

    /// <summary>Whether the element hides while there is nothing in it.</summary>
    public bool HidesWhenEmpty;

    /// <summary>Hides when empty.</summary>
    public ItemSlots() => HidesWhenEmpty = true;
}

/// <summary>One thing a <see cref="ConditionalText"/> can say.</summary>
public struct TextWhen
{
    /// <summary>When it says this: <c>quest == 1</c>, <c>has("golden gear")</c>. Empty: always.</summary>
    public string? When;

    /// <summary>What it says. Empty: the element hides.</summary>
    public string? Text;
}

/// <summary>
/// Makes a UI text say what fits the moment: the first line of the list whose condition holds. A quest line, a hint, a goal.
/// </summary>
/// <remarks>
/// It writes the <see cref="UiText"/> on the same element, or on the first one under it that has one, and hides the element
/// while no line fits. Conditions are the ones of conversations (<see cref="GameConditions"/>).
/// </remarks>
[SceneName("yeti.gameplay.conditional-text")]
public struct ConditionalText : IComponent
{
    /// <summary>The lines, asked from the top. Put one without a condition last, for everything else.</summary>
    public TextWhen[]? Lines;
}

/// <summary>
/// On a player: shows what the interact button would do now, over the thing it would do it to: <c>E  Talk</c>.
/// </summary>
/// <remarks>
/// The words come from the thing's <see cref="Interactable.Prompt"/>: a key of the game's string tables, or the words themselves.
/// Yeti's own (<c>prompt.talk</c>, <c>prompt.take</c>, <c>prompt.open</c>) are English without a table.
/// </remarks>
[SceneName("yeti.gameplay.interact-prompt")]
public struct InteractPrompt : IComponent
{
    /// <summary>Whether it shows.</summary>
    public bool Enabled;

    /// <summary>How far above the thing's point it is. 1.3 by default.</summary>
    [Range(-10, 10)]
    public float Height;

    /// <summary>The size of the letters.</summary>
    [Range(8, 60), Unit(FieldUnit.Pixels)]
    public float TextSize;

    /// <summary>The colour of the words.</summary>
    public Color Color;

    /// <summary>The colour of the key.</summary>
    public Color KeyColor;

    /// <summary>The colour behind.</summary>
    public Color BackColor;

    /// <summary>The font. Without one, the built-in one.</summary>
    public Font Font;

    /// <summary>White words and a yellow key on dark, 1.3 above.</summary>
    public InteractPrompt()
    {
        Enabled = true;
        Height = 1.3f;
        TextSize = 22f;
        Color = Color.White;
        KeyColor = new Color(255, 208, 96);
        BackColor = new Color(16, 18, 24, 200);
    }
}

/// <summary>On a character that carries things: what you hear and see when it gets one.</summary>
[SceneName("yeti.gameplay.item-effects")]
public struct ItemEffects : IComponent
{
    /// <summary>Whether they show and sound.</summary>
    public bool Enabled;

    /// <summary>The sound.</summary>
    public Sound Sound;

    /// <summary>How loud. 70% by default.</summary>
    [Range(0, 100), Unit(FieldUnit.Percent)]
    public float Volume;

    /// <summary>Whether the item's name rises from the character: "+3 gold bolt".</summary>
    public bool ShowsName;

    /// <summary>The colour of the name.</summary>
    [ShowIf(nameof(ShowsName))]
    public Color NameColor;

    /// <summary>Shows the name in gold; no sound yet.</summary>
    public ItemEffects()
    {
        Enabled = true;
        Volume = 0.7f;
        ShowsName = true;
        NameColor = new Color(255, 208, 96);
    }
}

/// <summary>
/// Runs the components of a HUD: <see cref="Hud"/>, <see cref="HealthGauge"/>, <see cref="ItemSlots"/> and <see cref="ConditionalText"/>,
/// and announces the buttons that were pressed.
/// </summary>
internal sealed class HudSystem(PlayerHold hold, GameConditions conditions, UiSlotGrids grids, UiEvents ui, GameplayEvents events) : GameSystem
{
    private readonly List<Entity> _hide = [], _show = [], _new = [];
    private Query<Hud> _huds = null!;
    private Query<HealthGauge> _fresh = null!;
    private Query<HealthGauge, HealthGaugeState> _gauges = null!;
    private Query<ItemSlots, UiSlotGrid> _items = null!;
    private Query<ConditionalText> _texts = null!;
    private Query<PlayerControl> _players = null!;

    protected override void OnAttach()
    {
        _huds = World.Query<Hud>();
        _fresh = World.Query<HealthGauge>().Without<HealthGaugeState>();
        _gauges = World.Query<HealthGauge, HealthGaugeState>();
        _items = World.Query<ItemSlots, UiSlotGrid>();
        _texts = World.Query<ConditionalText>();
        _players = World.Query<PlayerControl>();
    }

    protected override void OnUpdate()
    {
        if (!Playing.Is(Resources)) return; // edit mode: the HUD is as you made it
        foreach (ref readonly var pressed in ui.Clicked)
        {
            if (!pressed.Entity.IsAlive || !pressed.Entity.Has<UiButton>()) continue;
            var canvas = pressed.Entity;
            while (canvas.IsAlive && !canvas.Has<UiCanvas>()) canvas = canvas.Parent;
            events.Raise(new ButtonPressed(pressed.Entity, canvas));
        }
        Entity player = default;
        foreach (var chunk in _players.Chunks)
            if (chunk.Length > 0)
            {
                player = chunk.Entities[0];
                break;
            }
        foreach (var chunk in _huds.Chunks)
            for (var i = 0; i < chunk.Length; i++) SetShown(chunk.Entities[i], !(chunk.Span1[i].HidesInMenus && hold.HoldsAll));
        foreach (var chunk in _fresh.Chunks)
            foreach (var entity in chunk.Entities) _new.Add(entity);
        foreach (var entity in _new) entity.Add(new HealthGaugeState { Shown = float.NaN, Usual = entity.TryGet<UiPanel>(out var panel) ? panel.Color : Color.White });
        _new.Clear();
        foreach (var chunk in _gauges.Chunks)
            for (var i = 0; i < chunk.Length; i++)
                Gauge(chunk.Entities[i], chunk.Span1[i], ref chunk.Span2[i], chunk.Span1[i].Of.IsAlive ? chunk.Span1[i].Of : player);
        foreach (var chunk in _items.Chunks)
            for (var i = 0; i < chunk.Length; i++) Slots(chunk.Entities[i], chunk.Span1[i], chunk.Span2[i].SlotCount, chunk.Span1[i].Of.IsAlive ? chunk.Span1[i].Of : player);
        foreach (var chunk in _texts.Chunks)
            for (var i = 0; i < chunk.Length; i++) Say(chunk.Entities[i], chunk.Span1[i].Lines);
        // Tags are structural: after the queries.
        foreach (var entity in _hide) entity.AddTag<UiHidden>();
        foreach (var entity in _show) entity.RemoveTag<UiHidden>();
        _hide.Clear();
        _show.Clear();
    }

    private void SetShown(Entity entity, bool shown)
    {
        if (entity.HasTag<UiHidden>() == !shown) return;
        (shown ? _show : _hide).Add(entity);
    }

    private void Gauge(Entity entity, in HealthGauge gauge, ref HealthGaugeState state, Entity of)
    {
        var left = of.IsAlive && of.TryGet<Health>(out var health) && health.Max > 0f ? Math.Clamp(health.Current / health.Max, 0f, 1f) : 0f;
        state.Shown = float.IsNaN(state.Shown) ? left : state.Shown + (left - state.Shown) * (1f - MathF.Exp(-14f * (float)App.Time.RealDelta));
        if (entity.Has<UiRect>()) entity.Get<UiRect>().AnchorMax.X = state.Shown;
        if (entity.Has<UiPanel>()) entity.Get<UiPanel>().Color = left < gauge.LowBelow ? gauge.LowColor : state.Usual;
    }

    private void Slots(Entity entity, in ItemSlots items, int slots, Entity of)
    {
        if (!grids.TryGetSource(entity, out var source) || source is not UiSlotGridData data || data.SlotCount != slots) grids.SetSource(entity, data = new UiSlotGridData(slots));
        var bag = of.IsAlive && of.TryGet<Inventory>(out var found) ? found : default;
        var slot = 0;
        foreach (ref readonly var look in items.Items.AsSpan())
        {
            var count = bag.Count(look.Item);
            if (count <= 0 || slot >= slots) continue;
            var now = data.Get(slot);
            if (!data.IsFilled(slot) || now.Icon != look.Icon || now.Count != count) data.Set(slot, new UiSlotContent(look.Icon, count, look.Tooltip));
            slot++;
        }
        SetShown(entity, slot > 0 || !items.HidesWhenEmpty);
        for (var i = slot; i < slots; i++)
            if (data.IsFilled(i)) data.Clear(i);
    }

    private void Say(Entity entity, TextWhen[]? lines)
    {
        string? says = null;
        foreach (ref readonly var line in lines.AsSpan())
            if (conditions.Hold(line.When))
            {
                says = line.Text;
                break;
            }
        SetShown(entity, !string.IsNullOrEmpty(says));
        if (!string.IsNullOrEmpty(says) && TextOf(entity) is { IsAlive: true } text) text.Get<UiText>().Text = says;
    }

    private static Entity TextOf(Entity entity)
    {
        if (entity.Has<UiText>()) return entity;
        foreach (var child in entity.Children)
            if (TextOf(child) is { IsAlive: true } found) return found;
        return default;
    }
}

/// <summary>Whether the game runs, rather than being edited.</summary>
internal static class Playing
{
    public static bool Is(Resources resources) => !resources.TryGet<Scripting.ScriptRunner>(out var scripts) || scripts.Running;
}

/// <summary>Draws <see cref="InteractPrompt"/>s, once the cameras are where they are this frame.</summary>
internal sealed class InteractPromptSystem(InteractionFinder finder, PlayerHold hold, InputActions actions, InputDevices devices, InputNames? names, Draw draw, Cameras cameras, Window window)
    : QuerySystem<InteractPrompt, PlayerControl>
{
    private bool _pad; // the player's last press was on a gamepad
    private string _key = "", _words = "";
    private (string? Action, bool Pad, int Bindings) _keyOf;
    private string? _wordsOf;

    protected override void OnUpdate()
    {
        if (App.Time.Paused || !Playing.Is(Resources)) return;
        NoteDevice();
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                var player = chunk.Entities[i];
                if (!chunk.Span1[i].Enabled || !chunk.Span2[i].Enabled || hold.Holds(player) || player.HasTag<Dead>()) continue;
                if (finder.TryFind(player, out var target, out var thing)) Show(chunk.Span1[i], chunk.Span2[i].InteractAction, target, thing);
            }
    }

    /// <summary>Whether the player has a gamepad in hand: what they touched last.</summary>
    private void NoteDevice()
    {
        if (devices.Mouse.Delta != Vector2.Zero || devices.WasKeyPressed(Key.W) || devices.WasKeyPressed(Key.A) || devices.WasKeyPressed(Key.S) || devices.WasKeyPressed(Key.D)) _pad = false;
        for (var pad = 0; pad < devices.GamepadCount; pad++)
        {
            if (!devices.IsGamepadConnected(pad)) continue;
            if (MathF.Abs(devices.GetGamepadAxis(pad, GamepadAxis.LeftX)) + MathF.Abs(devices.GetGamepadAxis(pad, GamepadAxis.LeftY)) > 0.5f) _pad = true;
        }
    }

    private void Show(in InteractPrompt prompt, string? action, Entity target, in Interactable thing)
    {
        Vector2 at;
        var world = Vector3.Transform(thing.Offset, target.ComputeWorldMatrix());
        if (target.Has<Transform2D>()) at = cameras.WorldToScreen(new Vector2(world.X, world.Y - prompt.Height * 40f));
        else if (!cameras.TryWorldToScreen(world + new Vector3(0, prompt.Height, 0), out at)) return;
        Words(action, thing.Prompt);
        var scale = window.ContentScale;
        var size = prompt.TextSize * scale;
        var key = draw.MeasureText(prompt.Font, _key, size).X;
        var words = draw.MeasureText(prompt.Font, _words, size).X;
        var gap = size * 0.5f;
        var width = key + (key > 0 && words > 0 ? gap : 0) + words;
        var corner = new Vector2(MathF.Round(at.X - width * 0.5f), MathF.Round(at.Y - size * 0.5f));
        var edge = new Vector2(size * 0.55f, size * 0.3f);
        draw.Screen.Rect(corner - edge, new Vector2(width, size) + edge * 2f, prompt.BackColor);
        if (key > 0) draw.Screen.Text(prompt.Font, _key, corner, size, prompt.KeyColor);
        if (words > 0) draw.Screen.Text(prompt.Font, _words, corner with { X = corner.X + width - words }, size, prompt.Color);
    }

    /// <summary>The key of the action and the words of the prompt; both only change when what they come from does.</summary>
    private void Words(string? action, string? prompt)
    {
        var found = !string.IsNullOrEmpty(action) && actions.TryGet(action, out var a) ? a : null;
        if (_keyOf != (action, _pad, found?.BindingsVersion ?? -1))
        {
            _keyOf = (action, _pad, found?.BindingsVersion ?? -1);
            _key = found == null || names == null ? "" : KeyName(found, names);
        }
        if (Resources.TryGet<Localizer>(out var localizer) && prompt != null && localizer.TryGet(prompt, out var translated)) (_words, _wordsOf) = (translated, null);
        else if (_wordsOf != (prompt ?? "")) (_words, _wordsOf) = (prompt switch { "prompt.talk" => "Talk", "prompt.take" => "Take", "prompt.open" => "Open", _ => prompt ?? "" }, prompt ?? "");
    }

    private string KeyName(InputAction action, InputNames input)
    {
        for (var i = 0; i < action.Bindings.Count; i++)
            if (action.Bindings[i][0].IsGamepad == _pad) return input.GetText(action, i);
        return action.Bindings.Count > 0 ? input.GetText(action, 0) : "";
    }
}

/// <summary>Runs <see cref="ItemEffects"/>.</summary>
internal sealed class ItemEffectsSystem(GameplayEvents events, AudioPlayer? audio, FloatingText? text) : GameSystem
{
    protected override void OnUpdate()
    {
        foreach (ref readonly var got in events.Frame<PickedUp>())
        {
            if (!got.Subject.IsAlive || !got.Subject.TryGet<ItemEffects>(out var effects) || !effects.Enabled) continue;
            if (effects.Sound.IsValid) audio?.Play(effects.Sound, effects.Volume);
            if (!effects.ShowsName || got.Item == null || text == null) continue;
            var up = got.Subject.Has<Transform2D>() ? new Vector3(0, -40f, 0) : new Vector3(0, 2.1f, 0);
            var style = new FloatingTextStyle { Color = effects.NameColor, Size = 26f, Duration = 1.6f };
            text.Spawn(got.Subject.WorldPosition() + up, got.Count > 1 ? $"+{got.Count} {got.Item}" : $"+ {got.Item}", style);
        }
    }
}

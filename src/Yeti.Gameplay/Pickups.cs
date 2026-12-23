using System.Numerics;
using Yeti.Combat;
using Yeti.Interaction;
using Yeti.Scenes;
using Yeti.Transforms;

namespace Yeti.Gameplay;

/// <summary>Some of one item.</summary>
public struct ItemStack
{
    /// <summary>The item's name, your choice: "coin", "red key".</summary>
    public string? Item;

    /// <summary>How many.</summary>
    [Range(0)]
    public int Count;
}

/// <summary>
/// What a character carries: item names and how many of each. Pickups add to it, doors look for their key in it, and scripts
/// read and change it. A character needs one to take pickups.
/// </summary>
/// <example><code>
/// ref var bag = ref player.Get&lt;Inventory&gt;();
/// if (bag.Remove("coin", 10)) bag.Add("sword");
/// </code></example>
[SceneName("yeti.gameplay.inventory")]
public struct Inventory : IComponent
{
    /// <summary>What it holds. Change it with <see cref="Add"/> and <see cref="Remove"/>.</summary>
    public ItemStack[]? Items;

    /// <summary>How many of <paramref name="item"/> it holds.</summary>
    public readonly int Count(string? item)
    {
        foreach (ref readonly var stack in Items.AsSpan())
            if (stack.Item == item) return stack.Count;
        return 0;
    }

    /// <summary>Adds <paramref name="count"/> of <paramref name="item"/> and returns how many it has now.</summary>
    public int Add(string item, int count = 1)
    {
        ArgumentException.ThrowIfNullOrEmpty(item);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        // A new array each time: copies of the component (a prefab's instances, a snapshot) share the old one.
        var items = Items ?? [];
        for (var i = 0; i < items.Length; i++)
        {
            if (items[i].Item != item) continue;
            Items = (ItemStack[])items.Clone();
            return Items[i].Count += count;
        }
        Items = [.. items, new ItemStack { Item = item, Count = count }];
        return count;
    }

    /// <summary>Takes <paramref name="count"/> of <paramref name="item"/> out; false, changing nothing, when it has fewer.</summary>
    public bool Remove(string item, int count = 1)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        var items = Items ?? [];
        for (var i = 0; i < items.Length; i++)
        {
            if (items[i].Item != item) continue;
            if (items[i].Count < count) return false;
            if (items[i].Count == count)
            {
                Items = [.. items[..i], .. items[(i + 1)..]];
                return true;
            }
            Items = (ItemStack[])items.Clone();
            Items[i].Count -= count;
            return true;
        }
        return count == 0;
    }
}

/// <summary>
/// Something to collect: coins, keys, potions. A character with an <see cref="Inventory"/> takes it by touching it, or, with
/// <see cref="PressToTake"/> on, by pressing interact near it.
/// </summary>
/// <remarks>Announces <see cref="PickedUp"/>. Change who may take what with your own <see cref="PickupRules"/>.</remarks>
[SceneName("yeti.gameplay.pickup")]
public struct Pickup : IComponent
{
    /// <summary>Whether it can be taken.</summary>
    public bool Enabled;

    /// <summary>The item it gives. Empty for one that only heals.</summary>
    public string? Item;

    /// <summary>How many it gives.</summary>
    [Range(0, SoftMax = 100)]
    public int Count;

    /// <summary>How much health it gives back. Somebody with full health leaves it, unless it gives an item too.</summary>
    [Range(0, SoftMax = 100)]
    public float Heals;

    /// <summary>How near a character must come.</summary>
    [Range(0, SoftMax = 5)]
    public float Radius;

    /// <summary>On: taken by pressing interact near it. Off: by touching it.</summary>
    public bool PressToTake;

    /// <summary>Seconds until it is back after it was taken; 0 for never.</summary>
    [Range(0, SoftMax = 60), Unit(FieldUnit.Seconds)]
    public float ComesBackAfter;

    /// <summary>One "coin", taken by touching it.</summary>
    public Pickup()
    {
        Enabled = true;
        Item = "coin";
        Count = 1;
        Radius = 0.75f;
    }
}

/// <summary>A <see cref="Pickup"/> that was taken and will be back. Added by itself, and removed when it is.</summary>
[SceneName("yeti.gameplay.pickup-state")]
public struct PickupState : IComponent
{
    /// <summary>Seconds until it is back.</summary>
    [Unit(FieldUnit.Seconds)]
    public float Left;

    /// <summary>Its scale before it was hidden.</summary>
    public Vector3 Scale;
}

/// <summary>Who may take which <see cref="Pickup"/>, and what they get. Replace one with a subclass in the resources.</summary>
public class PickupRules
{
    /// <summary>
    /// Whether <paramref name="who"/> takes <paramref name="pickup"/>. By default a living character with an
    /// <see cref="Inventory"/>, except when it only heals and they are at full health.
    /// </summary>
    public virtual bool CanTake(Entity who, Entity entity, in Pickup pickup) =>
        who.Has<Inventory>() && !who.HasTag<Dead>()
        && ((!string.IsNullOrEmpty(pickup.Item) && pickup.Count > 0) || (pickup.Heals > 0f && who.TryGet<Health>(out var health) && health.Current < health.Max));

    /// <summary>What taking it does: adds the items and heals. Returns how many of the item they have now.</summary>
    public virtual int Take(Entity who, Entity entity, in Pickup pickup, Damage damage)
    {
        ArgumentNullException.ThrowIfNull(damage);
        if (pickup.Heals > 0f) damage.Heal(who, pickup.Heals, entity);
        return string.IsNullOrEmpty(pickup.Item) || pickup.Count <= 0 ? 0 : who.Get<Inventory>().Add(pickup.Item, pickup.Count);
    }
}

/// <summary>Somebody took a pickup.</summary>
/// <param name="Subject">Who.</param>
/// <param name="Other">The pickup, which is gone after this step.</param>
/// <param name="Item">The item, or null when it only heals.</param>
/// <param name="Count">How many it gave.</param>
/// <param name="Total">How many they have now.</param>
public readonly record struct PickedUp(Entity Subject, Entity Other, string? Item, int Count, int Total) : IGameplayEvent;

/// <summary>Lets characters use the best <see cref="Interactable"/> in reach when they press interact.</summary>
internal sealed class UseSystem(InteractionFinder finder) : QuerySystem<CharacterInput>
{
    private readonly List<Entity> _users = [];

    protected override void OnUpdate()
    {
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                ref var input = ref chunk.Span1[i];
                if (input.Interact && !chunk.Entities[i].HasTag<Dead>()) _users.Add(chunk.Entities[i]);
                input.Interact = false;
            }
        foreach (var user in _users) finder.Interact(user); // scripts get the event here
        _users.Clear();
    }
}

/// <summary>Hands out <see cref="Pickup"/>s and brings them back.</summary>
internal sealed class PickupSystem(GameplayEvents events, CharacterBodies bodies, InteractionFinder finder, Removals removals, Damage damage) : GameSystem
{
    private const float Hidden = 1e-4f; // not 0: a zero scale can't be inverted

    private readonly List<Entity> _new = [], _touching = [], _back = [];
    private readonly List<(Entity Who, Entity Pickup)> _taken = [];
    private Query<Pickup> _query = null!, _noInteractable = null!;
    private Query<Pickup, PickupState> _hidden = null!;

    protected override void OnAttach()
    {
        _query = World.Query<Pickup>().Without<PickupState>();
        _noInteractable = World.Query<Pickup>().Without<Interactable>();
        _hidden = World.Query<Pickup, PickupState>();
    }

    protected override void OnUpdate()
    {
        ComeBack();
        if (_query.Count == 0) return;
        bodies.Refresh();
        MakeUsable();
        foreach (var chunk in _query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                ref readonly var pickup = ref chunk.Span1[i];
                if (!pickup.Enabled || pickup.PressToTake) continue;
                bodies.Overlap(CombatShape.Sphere(pickup.Radius).ToWorld(chunk.Entities[i].ComputeWorldMatrix()), _touching);
                foreach (var who in _touching) _taken.Add((who, chunk.Entities[i]));
            }
        foreach (ref readonly var use in finder.Events)
            if (use.Target.IsAlive && use.Interactor.IsAlive && use.Target.TryGet<Pickup>(out var pickup) && pickup is { Enabled: true, PressToTake: true })
                _taken.Add((use.Interactor, use.Target));
        foreach (var (who, entity) in _taken)
            if (who.IsAlive && entity.IsAlive && entity.TryGet<Pickup>(out var pickup) && pickup.Enabled && !entity.Has<PickupState>()) Take(who, entity, pickup);
        _taken.Clear();
    }

    private void Take(Entity who, Entity entity, in Pickup pickup)
    {
        var rules = Resources.Get<PickupRules>();
        if (!rules.CanTake(who, entity, pickup)) return;
        var total = rules.Take(who, entity, pickup, damage);
        events.Raise(new PickedUp(who, entity, string.IsNullOrEmpty(pickup.Item) ? null : pickup.Item, pickup.Count, total));
        if (entity.Has<Interactable>()) entity.Get<Interactable>().Enabled = false;
        if (pickup.ComesBackAfter > 0f)
        {
            entity.Add(new PickupState { Left = pickup.ComesBackAfter, Scale = Scale(entity, Vector3.One * Hidden) });
            return;
        }
        entity.Get<Pickup>().Enabled = false;
        removals.Add(entity);
    }

    private void ComeBack()
    {
        if (_hidden.Count == 0) return;
        foreach (var chunk in _hidden.Chunks)
            for (var i = 0; i < chunk.Length; i++)
                if ((chunk.Span2[i].Left -= Delta) <= 0f) _back.Add(chunk.Entities[i]);
        foreach (var entity in _back)
        {
            Scale(entity, entity.Get<PickupState>().Scale);
            entity.Remove<PickupState>();
            if (entity.Has<Interactable>()) entity.Get<Interactable>().Enabled = true;
        }
        _back.Clear();
    }

    /// <summary>Gives the pickups that are taken with a press something to press on.</summary>
    private void MakeUsable()
    {
        if (_noInteractable.Count == 0) return;
        foreach (var chunk in _noInteractable.Chunks)
            for (var i = 0; i < chunk.Length; i++)
                if (chunk.Span1[i].PressToTake) _new.Add(chunk.Entities[i]);
        foreach (var entity in _new) entity.Add(new Interactable("prompt.take", MathF.Max(entity.Get<Pickup>().Radius, 0.1f)));
        _new.Clear();
    }

    /// <summary>Sets the scale of a 2D or 3D object and returns what it was.</summary>
    private static Vector3 Scale(Entity entity, Vector3 scale)
    {
        if (entity.TryGet<Transform3D>(out var t3))
        {
            entity.Teleport(t3 with { Scale = scale });
            return t3.Scale;
        }
        if (!entity.TryGet<Transform2D>(out var t2)) return Vector3.One;
        entity.Teleport(t2 with { Scale = new Vector2(scale.X, scale.Y) });
        return new Vector3(t2.Scale, 1f);
    }
}

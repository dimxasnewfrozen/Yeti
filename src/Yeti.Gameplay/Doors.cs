using System.Numerics;
using Yeti.Combat;
using Yeti.Interaction;
using Yeti.Scenes;
using Yeti.Transforms;

namespace Yeti.Gameplay;

/// <summary>What opens a <see cref="Door"/>.</summary>
public enum OpensWhen
{
    /// <summary>Somebody comes near.</summary>
    Near,

    /// <summary>Somebody near it presses interact, which also closes it.</summary>
    Used,

    /// <summary>Only a script or an event, with <see cref="Door.Open"/>.</summary>
    Told,
}

/// <summary>Who can open a <see cref="Door"/>.</summary>
public enum OpensFor
{
    /// <summary>Characters with a <see cref="PlayerControl"/>.</summary>
    Players,

    /// <summary>Every character.</summary>
    Anyone,
}

/// <summary>
/// A door, a gate or a lid: it slides or swings from where it is placed (closed) to open, by itself when somebody comes near,
/// or when they use it. It can need a key.
/// </summary>
/// <remarks>
/// Announces <see cref="DoorOpened"/>, <see cref="DoorClosed"/> and <see cref="DoorLocked"/>. For it to block the way, give it
/// a collider and a kinematic body. Scripts call <see cref="Open"/> and <see cref="Close"/>. Change who may pass with your own
/// <see cref="DoorRules"/>.
/// </remarks>
[SceneName("yeti.gameplay.door")]
public struct Door : IComponent
{
    /// <summary>Whether it moves.</summary>
    public bool Enabled;

    /// <summary>What opens it: somebody near, somebody using it, or only a script.</summary>
    public OpensWhen OpensWhen;

    /// <summary>Who can open it: players, or every character.</summary>
    [ShowIf(nameof(OpensWhen), OpensWhen.Near, OpensWhen.Used)]
    public OpensFor OpensFor;

    /// <summary>How near they must be to where it stands when closed.</summary>
    [ShowIf(nameof(OpensWhen), OpensWhen.Near, OpensWhen.Used), Range(0, SoftMax = 10)]
    public float Radius;

    /// <summary>An item they must carry (<see cref="Inventory"/>) to open it; empty for none.</summary>
    [ShowIf(nameof(OpensWhen), OpensWhen.Near, OpensWhen.Used)]
    public string? Key;

    /// <summary>Whether opening it takes the key away. It stays unlocked then.</summary>
    [ShowIf(nameof(Key))]
    public bool UsesUpKey;

    /// <summary>How far it moves to open.</summary>
    [Header("Movement")]
    public Vector3 Slide;

    /// <summary>How far it turns to open, in degrees: about its up axis in 3D.</summary>
    [Range(-180, 180), Unit(FieldUnit.Degrees)]
    public float Swing;

    /// <summary>Where the hinge is, relative to the object: the point it swings around.</summary>
    [ShowIf(nameof(Swing))]
    public Vector3 Hinge;

    /// <summary>Seconds it takes to open or close.</summary>
    [Range(0, SoftMax = 5), Unit(FieldUnit.Seconds)]
    public float Seconds;

    /// <summary>Whether it closes again by itself.</summary>
    public bool Closes;

    /// <summary>Seconds it stays open before it closes, counted from when nobody is near.</summary>
    [ShowIf(nameof(Closes)), Range(0, SoftMax = 20), Unit(FieldUnit.Seconds)]
    public float StaysOpen;

    /// <summary>Slides up 2.2 when a player comes within 3, in half a second, and closes 2 seconds after they left.</summary>
    public Door()
    {
        Enabled = true;
        Radius = 3f;
        Slide = new Vector3(0, 2.2f, 0);
        Seconds = 0.5f;
        Closes = true;
        StaysOpen = 2f;
    }

    /// <summary>Opens a door from code, whatever its key. False when it isn't a door, or its scene hasn't run a step yet.</summary>
    public static bool Open(Entity door) => Set(door, true);

    /// <summary>Closes a door from code.</summary>
    public static bool Close(Entity door) => Set(door, false);

    private static bool Set(Entity door, bool open)
    {
        if (!door.IsAlive || !door.Has<DoorState>()) return false;
        ref var state = ref door.Get<DoorState>();
        state.WantOpen = open;
        state.Left = door.TryGet<Door>(out var d) ? d.StaysOpen : 0f;
        return true;
    }
}

/// <summary>Where a <see cref="Door"/> is between closed and open. Added by itself.</summary>
[SceneName("yeti.gameplay.door-state")]
public struct DoorState : IComponent
{
    /// <summary>0 closed to 1 open.</summary>
    [Unit(FieldUnit.Percent)]
    public float Openness;

    /// <summary>Whether it is opening or open, rather than closing or closed.</summary>
    public bool WantOpen;

    /// <summary>Whether it isn't closed: from when it starts to open until it has closed.</summary>
    public bool IsOpen;

    /// <summary>Whether its key was used up.</summary>
    public bool Unlocked;

    /// <summary>Seconds until it closes.</summary>
    [Unit(FieldUnit.Seconds)]
    public float Left;

    /// <summary>Its closed position, relative to its parent.</summary>
    public Vector3 Position;

    /// <summary>Its closed rotation in 3D, relative to its parent.</summary>
    public Quaternion Rotation;

    /// <summary>Its closed rotation in 2D, in radians.</summary>
    [Unit(FieldUnit.Radians)]
    public float Angle;

    /// <summary>Whether somebody without the key is standing there, so it is announced once.</summary>
    [Transient] public bool Refused;

    /// <summary>Closed, where the door is now.</summary>
    internal static DoorState For(Entity entity)
    {
        var state = new DoorState { Rotation = Quaternion.Identity };
        if (entity.TryGet<Transform3D>(out var t3)) (state.Position, state.Rotation) = (t3.Position, t3.Rotation);
        else if (entity.TryGet<Transform2D>(out var t2)) (state.Position, state.Angle) = (new Vector3(t2.Position, 0), t2.Rotation);
        return state;
    }
}

/// <summary>Who may open which <see cref="Door"/>. Replace it with a subclass in the resources.</summary>
public class DoorRules
{
    /// <summary>
    /// Whether <paramref name="who"/> can open <paramref name="entity"/>. By default when the door is unlocked, has no key, or
    /// they carry it.
    /// </summary>
    public virtual bool CanOpen(Entity who, Entity entity, in Door door, in DoorState state) =>
        state.Unlocked || string.IsNullOrEmpty(door.Key) || (who.TryGet<Inventory>(out var inventory) && inventory.Count(door.Key) > 0);
}

/// <summary>A door starts to open.</summary>
/// <param name="Subject">The door.</param>
/// <param name="Other">Who opened it, or a null entity for a script.</param>
public readonly record struct DoorOpened(Entity Subject, Entity Other) : IGameplayEvent;

/// <summary>A door has closed.</summary>
/// <param name="Subject">The door.</param>
public readonly record struct DoorClosed(Entity Subject) : IGameplayEvent
{
    /// <inheritdoc />
    public Entity Other => default;
}

/// <summary>Somebody tried to open a door without its key.</summary>
/// <param name="Subject">The door.</param>
/// <param name="Other">Who.</param>
/// <param name="Key">The item it needs.</param>
public readonly record struct DoorLocked(Entity Subject, Entity Other, string? Key) : IGameplayEvent;

/// <summary>Opens, closes and moves <see cref="Door"/>s.</summary>
internal sealed class DoorSystem(GameplayEvents events, CharacterBodies bodies, InteractionFinder finder) : QuerySystem<Door, DoorState>
{
    private readonly List<Entity> _new = [], _near = [];
    private Query<Door> _fresh = null!;

    protected override void OnAttach() => _fresh = World.Query<Door>().Without<DoorState>();

    protected override void OnUpdate()
    {
        SetUp();
        if (Query.Count == 0) return;
        bodies.Refresh();
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
                if (chunk.Span1[i].Enabled) Step(chunk.Entities[i], chunk.Span1[i], ref chunk.Span2[i]);
    }

    private void SetUp()
    {
        if (_fresh.Count == 0) return;
        foreach (var chunk in _fresh.Chunks)
            foreach (var entity in chunk.Entities) _new.Add(entity);
        foreach (var entity in _new)
        {
            entity.Add(DoorState.For(entity));
            var door = entity.Get<Door>();
            if (door.OpensWhen == OpensWhen.Used && !entity.Has<Interactable>()) entity.Add(new Interactable("prompt.open", door.Radius));
        }
        _new.Clear();
    }

    private void Step(Entity entity, in Door door, ref DoorState state)
    {
        var was = state.Openness;
        Entity by = default;
        var near = false;
        if (door.OpensWhen == OpensWhen.Near)
        {
            bodies.Overlap(CombatShape.Sphere(door.Radius).ToWorld(Matrix4x4.CreateTranslation(ClosedAt(entity, state))), _near);
            var refused = false;
            foreach (var who in _near)
            {
                if (who.HasTag<Dead>() || !Fits(door, who)) continue;
                near = TryOpen(entity, door, ref state, who, announceRefusal: !state.Refused, out var opened);
                refused |= !near;
                if (opened) by = who;
                if (near) break;
            }
            state.Refused = refused && !near;
        }
        else if (door.OpensWhen == OpensWhen.Used)
        {
            foreach (ref readonly var use in finder.Events)
            {
                if (use.Target != entity || !use.Interactor.IsAlive || !Fits(door, use.Interactor)) continue;
                if (state.WantOpen) state.WantOpen = false;
                else if (TryOpen(entity, door, ref state, use.Interactor, announceRefusal: true, out _)) by = use.Interactor;
            }
        }

        if (state.WantOpen && door.Closes && !near && state.Openness >= 1f)
        {
            state.Left -= Delta;
            if (state.Left <= 0f) state.WantOpen = false;
        }
        var step = door.Seconds > 0f ? Delta / door.Seconds : 1f;
        state.Openness = Math.Clamp(state.Openness + (state.WantOpen ? step : -step), 0f, 1f);
        // Said once, whoever asked: somebody near, a press, or a script since the last step.
        if (state.WantOpen && !state.IsOpen)
        {
            state.IsOpen = true;
            events.Raise(new DoorOpened(entity, by));
        }
        else if (state.IsOpen && !state.WantOpen && state.Openness <= 0f)
        {
            state.IsOpen = false;
            events.Raise(new DoorClosed(entity));
        }
        if (state.Openness == was) return;
        Place(entity, door, state);
        // It is used where it stands when closed, wherever it moved.
        if (door.OpensWhen == OpensWhen.Used && entity.Has<Interactable>() && Matrix4x4.Invert(entity.ComputeWorldMatrix(), out var inverse))
            entity.Get<Interactable>().Offset = Vector3.Transform(ClosedAt(entity, state), inverse);
    }

    private static bool Fits(in Door door, Entity who) => door.OpensFor == OpensFor.Anyone || who.Has<PlayerControl>();

    /// <summary>Opens the door for somebody, if they may. <paramref name="opened"/>: it wasn't open yet.</summary>
    private bool TryOpen(Entity entity, in Door door, ref DoorState state, Entity who, bool announceRefusal, out bool opened)
    {
        opened = false;
        if (!state.WantOpen && !Resources.Get<DoorRules>().CanOpen(who, entity, door, state))
        {
            if (announceRefusal) events.Raise(new DoorLocked(entity, who, door.Key));
            return false;
        }
        opened = !state.WantOpen;
        if (opened && door.UsesUpKey && !state.Unlocked && !string.IsNullOrEmpty(door.Key) && who.Has<Inventory>())
        {
            who.Get<Inventory>().Remove(door.Key);
            state.Unlocked = true;
        }
        state.WantOpen = true;
        state.Left = door.StaysOpen;
        return true;
    }

    private static Vector3 ClosedAt(Entity entity, in DoorState state) => Vector3.Transform(state.Position, entity.ParentWorldMatrix());

    private static void Place(Entity entity, in Door door, in DoorState state)
    {
        var t = state.Openness;
        t = t * t * (3f - 2f * t);
        if (entity.Has<Transform3D>())
        {
            ref var transform = ref entity.Get<Transform3D>();
            var turned = state.Rotation * Quaternion.CreateFromAxisAngle(Vector3.UnitY, door.Swing * t * (MathF.PI / 180f));
            var hinge = door.Hinge * transform.Scale;
            transform.Rotation = turned;
            transform.Position = state.Position + Vector3.Transform(door.Slide * t, state.Rotation) + Vector3.Transform(hinge, state.Rotation) - Vector3.Transform(hinge, turned);
        }
        else if (entity.Has<Transform2D>())
        {
            ref var transform = ref entity.Get<Transform2D>();
            var angle = state.Angle + door.Swing * t * (MathF.PI / 180f);
            var hinge = new Vector2(door.Hinge.X, door.Hinge.Y) * transform.Scale;
            var slide = Vector2.Transform(new Vector2(door.Slide.X, door.Slide.Y) * t, Matrix3x2.CreateRotation(state.Angle));
            transform.Rotation = angle;
            transform.Position = new Vector2(state.Position.X, state.Position.Y) + slide
                + Vector2.Transform(hinge, Matrix3x2.CreateRotation(state.Angle)) - Vector2.Transform(hinge, Matrix3x2.CreateRotation(angle));
        }
    }
}

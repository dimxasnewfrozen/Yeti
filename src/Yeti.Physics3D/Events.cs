using System.Numerics;

namespace Yeti.Physics3D;

/// <summary>Two solid colliders started or stopped touching.</summary>
public readonly struct ContactEvent3D
{
    /// <summary>The first entity.</summary>
    public readonly Entity A;

    /// <summary>The second entity.</summary>
    public readonly Entity B;

    /// <summary>
    /// For begin events, the contact normal pointing from <see cref="A"/> to <see cref="B"/> (unit length).
    /// Zero for end events, or if the contact was already gone when events were collected.
    /// </summary>
    public readonly Vector3 Normal;

    internal ContactEvent3D(Entity a, Entity b, Vector3 normal)
    {
        A = a;
        B = b;
        Normal = normal;
    }
}

/// <summary>A collider entered or left a trigger (<see cref="Collider3D.IsTrigger"/>).</summary>
public readonly struct TriggerEvent3D
{
    /// <summary>The entity with the trigger collider.</summary>
    public readonly Entity Trigger;

    /// <summary>The entity that entered or left it.</summary>
    public readonly Entity Other;

    internal TriggerEvent3D(Entity trigger, Entity other)
    {
        Trigger = trigger;
        Other = other;
    }
}

/// <summary>The closest hit of <see cref="PhysicsWorld3D.Raycast(Vector3, Vector3, float, uint, out RaycastHit3D)"/>.</summary>
public struct RaycastHit3D
{
    /// <summary>The entity hit.</summary>
    public Entity Entity;

    /// <summary>The hit point in world space (meters).</summary>
    public Vector3 Point;

    /// <summary>The surface normal at the hit point (unit length).</summary>
    public Vector3 Normal;

    /// <summary>How far along the ray the hit is, from 0 (origin) to 1 (origin + direction * distance).</summary>
    public float Fraction;

    /// <summary>The distance from the ray origin to <see cref="Point"/>, in meters.</summary>
    public float Distance;
}

/// <summary>
/// The collision and trigger events of the latest physics step. A resource added by <see cref="Physics3DPlugin"/>.
/// </summary>
/// <remarks>
/// <para>
/// The buffers are filled by the physics step in <see cref="Phase.FixedUpdate"/> and cleared at the start of the
/// next physics step. The step runs at <see cref="SystemOrder.Physics"/>, so fixed systems at
/// <see cref="SystemOrder.Default"/> see this step's events, and systems at <see cref="SystemOrder.BeforePhysics"/>
/// see the previous step's (also fine, as long as you read them exactly once per step). Reading them in
/// <see cref="Phase.Update"/> is unreliable: a frame can run zero or several fixed steps.
/// </para>
/// <para>
/// Entities in events may no longer be alive (an end event for a deleted entity is reported on the step after
/// deletion); check <see cref="Entity.IsAlive"/> before touching their components. Spans are valid until the
/// next step; don't keep them.
/// </para>
/// <para>
/// <b>Scripts:</b> when a <see cref="Scripting.ScriptRunner"/> is running, the step system also raises each event on
/// the scripts of the entities involved (<see cref="CollisionEnter3D"/>, <see cref="CollisionExit3D"/>,
/// <see cref="TriggerEnter3D"/>, <see cref="TriggerExit3D"/>, and <see cref="JointBrokenEvent3D"/> on the joint's
/// entity). That happens right after this resource is filled, in the same system at <see cref="SystemOrder.Physics"/>,
/// so script handlers run before fixed systems at <see cref="SystemOrder.Default"/> read these spans (and before
/// <see cref="Scripting.Script.OnFixedUpdate"/>). Order: begin contacts, end contacts, trigger enters, trigger exits,
/// joint breaks; within a pair, A (or the trigger) first. Entities without scripts cost one lookup and get nothing.
/// </para>
/// </remarks>
public sealed class CollisionEvents3D
{
    internal readonly EventBuffer<ContactEvent3D> BeginBuffer = new();
    internal readonly EventBuffer<ContactEvent3D> EndBuffer = new();
    internal readonly EventBuffer<TriggerEvent3D> EnterBuffer = new();
    internal readonly EventBuffer<TriggerEvent3D> ExitBuffer = new();
    internal readonly EventBuffer<JointBrokenEvent3D> JointBrokenBuffer = new();

    internal CollisionEvents3D() { }

    /// <summary>Pairs of solid colliders that started touching this step.</summary>
    public ReadOnlySpan<ContactEvent3D> Begin => BeginBuffer.Span;

    /// <summary>Pairs of solid colliders that stopped touching this step (or were destroyed while touching).</summary>
    public ReadOnlySpan<ContactEvent3D> End => EndBuffer.Span;

    /// <summary>Colliders that started overlapping a trigger this step.</summary>
    public ReadOnlySpan<TriggerEvent3D> TriggerEnter => EnterBuffer.Span;

    /// <summary>Colliders that stopped overlapping a trigger this step (or were destroyed while inside).</summary>
    public ReadOnlySpan<TriggerEvent3D> TriggerExit => ExitBuffer.Span;

    /// <summary>
    /// Joints that broke this step (<see cref="Joint3D.BreakForce"/>/<see cref="Joint3D.BreakTorque"/> exceeded) or lost
    /// one of their bodies. Each break is reported once.
    /// </summary>
    public ReadOnlySpan<JointBrokenEvent3D> JointBroken => JointBrokenBuffer.Span;

    internal void Clear()
    {
        BeginBuffer.Clear();
        EndBuffer.Clear();
        EnterBuffer.Clear();
        ExitBuffer.Clear();
        JointBrokenBuffer.Clear();
    }
}

/// <summary>A growable array that keeps its storage across clears.</summary>
internal sealed class EventBuffer<T>
{
    private T[] _items = new T[16];
    private int _count;

    public ReadOnlySpan<T> Span => new(_items, 0, _count);

    public void Add(in T item)
    {
        if (_count == _items.Length)
            Array.Resize(ref _items, _items.Length * 2);
        _items[_count++] = item;
    }

    public void Clear() => _count = 0;
}

using System.Numerics;
using Yeti.Scripting;

namespace Yeti.Physics3D;

/// <summary>
/// Raised on a script (<see cref="IScriptHandler{TEvent}"/>) when its entity's solid collider starts touching another.
/// Both entities of the pair receive it, each as <see cref="Self"/>.
/// </summary>
/// <remarks>
/// Raised right after the physics step that produced it, inside <see cref="SystemOrder.Physics"/>, after
/// <see cref="CollisionEvents3D"/> is filled and before any fixed system at <see cref="SystemOrder.Default"/> runs.
/// Only entities with scripts receive it, and only while <see cref="ScriptRunner.Running"/> is true.
/// </remarks>
public readonly struct CollisionEnter3D
{
    /// <summary>The entity whose scripts receive the event.</summary>
    public readonly Entity Self;

    /// <summary>The entity it touched.</summary>
    public readonly Entity Other;

    /// <summary>The contact normal pointing from <see cref="Self"/> to <see cref="Other"/> (unit length); zero if unknown.</summary>
    public readonly Vector3 Normal;

    internal CollisionEnter3D(Entity self, Entity other, Vector3 normal)
    {
        Self = self;
        Other = other;
        Normal = normal;
    }
}

/// <summary>
/// Raised on a script when its entity's solid collider stops touching another (or the other was destroyed). Both
/// entities receive it while they are alive. Same timing as <see cref="CollisionEnter3D"/>.
/// </summary>
public readonly struct CollisionExit3D
{
    /// <summary>The entity whose scripts receive the event.</summary>
    public readonly Entity Self;

    /// <summary>The entity it stopped touching; may no longer be alive.</summary>
    public readonly Entity Other;

    internal CollisionExit3D(Entity self, Entity other)
    {
        Self = self;
        Other = other;
    }
}

/// <summary>
/// Raised on a script when a collider enters a trigger (<see cref="Collider3D.IsTrigger"/>). Both the trigger's
/// entity and the entering one receive it; <see cref="SelfIsTrigger"/> tells them apart. Same timing as
/// <see cref="CollisionEnter3D"/>.
/// </summary>
public readonly struct TriggerEnter3D
{
    /// <summary>The entity whose scripts receive the event.</summary>
    public readonly Entity Self;

    /// <summary>The other entity of the pair.</summary>
    public readonly Entity Other;

    /// <summary>True when <see cref="Self"/> owns the trigger collider; false when <see cref="Self"/> entered <see cref="Other"/>'s trigger.</summary>
    public readonly bool SelfIsTrigger;

    internal TriggerEnter3D(Entity self, Entity other, bool selfIsTrigger)
    {
        Self = self;
        Other = other;
        SelfIsTrigger = selfIsTrigger;
    }
}

/// <summary>
/// Raised on a script when a collider leaves a trigger (or was destroyed inside it). Both entities receive it while
/// they are alive. Same timing as <see cref="CollisionEnter3D"/>.
/// </summary>
public readonly struct TriggerExit3D
{
    /// <summary>The entity whose scripts receive the event.</summary>
    public readonly Entity Self;

    /// <summary>The other entity of the pair; may no longer be alive.</summary>
    public readonly Entity Other;

    /// <summary>True when <see cref="Self"/> owns the trigger collider.</summary>
    public readonly bool SelfIsTrigger;

    internal TriggerExit3D(Entity self, Entity other, bool selfIsTrigger)
    {
        Self = self;
        Other = other;
        SelfIsTrigger = selfIsTrigger;
    }
}

/// <summary>
/// Forwards one step's <see cref="CollisionEvents3D"/> to entity scripts. Cheap when unused: returns at once without a
/// <see cref="ScriptRunner"/>, while it isn't running, or while no entity has scripts; otherwise each event costs a
/// dictionary lookup per entity, and entities without scripts receive nothing. Allocation-free.
/// </summary>
internal static class ScriptEventRaiser3D
{
    public static void Raise(ScriptRunner? runner, CollisionEvents3D events)
    {
        if (runner is not { Running: true } || runner.EntityCount == 0) return;

        foreach (ref readonly var e in events.Begin)
        {
            if (e.A.IsAlive) runner.Raise(e.A, new CollisionEnter3D(e.A, e.B, e.Normal));
            if (e.B.IsAlive) runner.Raise(e.B, new CollisionEnter3D(e.B, e.A, -e.Normal));
        }
        foreach (ref readonly var e in events.End)
        {
            if (e.A.IsAlive) runner.Raise(e.A, new CollisionExit3D(e.A, e.B));
            if (e.B.IsAlive) runner.Raise(e.B, new CollisionExit3D(e.B, e.A));
        }
        foreach (ref readonly var e in events.TriggerEnter)
        {
            if (e.Trigger.IsAlive) runner.Raise(e.Trigger, new TriggerEnter3D(e.Trigger, e.Other, true));
            if (e.Other.IsAlive) runner.Raise(e.Other, new TriggerEnter3D(e.Other, e.Trigger, false));
        }
        foreach (ref readonly var e in events.TriggerExit)
        {
            if (e.Trigger.IsAlive) runner.Raise(e.Trigger, new TriggerExit3D(e.Trigger, e.Other, true));
            if (e.Other.IsAlive) runner.Raise(e.Other, new TriggerExit3D(e.Other, e.Trigger, false));
        }
        foreach (ref readonly var e in events.JointBroken)
            if (e.Joint.IsAlive) runner.Raise(e.Joint, e);
    }
}

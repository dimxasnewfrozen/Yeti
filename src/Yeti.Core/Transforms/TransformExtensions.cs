using Friflo.Engine.ECS;

namespace Yeti.Transforms;

/// <summary>Transform helpers for Friflo entities.</summary>
/// <remarks>
/// <b>Reparenting interpolated entities:</b> <see cref="PreviousTransform2D"/>/<see cref="PreviousTransform3D"/> are
/// local to the parent, so after <c>AddChild</c>/<c>RemoveChild</c> the old snapshot no longer matches the new
/// parent space. <see cref="TransformPlugin"/> detects parent changes and snaps Previous* to the current transform
/// in the next <see cref="Phase.PostUpdate"/>, so the entity jumps for one frame instead of smearing. Call
/// <see cref="Teleport(Entity, Transform2D)"/> yourself after reparenting if you rely on Previous* before then
/// or run propagation without the plugin.
/// </remarks>
public static class TransformExtensions
{
    /// <summary>
    /// Opts the entity into render interpolation by adding <see cref="PreviousTransform2D"/> and/or
    /// <see cref="PreviousTransform3D"/> (for each transform it has), initialised to the current transform.
    /// </summary>
    /// <remarks>This is a structural change; don't call it while iterating a query over the entity.</remarks>
    /// <returns>The same entity, for chaining.</returns>
    /// <exception cref="InvalidOperationException">The entity has neither transform.</exception>
    public static Entity EnableInterpolation(this Entity entity)
    {
        var any = false;
        if (entity.TryGetComponent<Transform3D>(out var t3))
        {
            entity.AddComponent(new PreviousTransform3D { Value = t3 });
            any = true;
        }
        if (entity.TryGetComponent<Transform2D>(out var t2))
        {
            entity.AddComponent(new PreviousTransform2D { Value = t2 });
            any = true;
        }
        if (!any)
            throw new InvalidOperationException($"Entity {entity.Id} has no Transform2D or Transform3D to interpolate.");
        return entity;
    }

    /// <summary>
    /// Sets (or adds) the entity's <see cref="Transform2D"/> and, if present, its <see cref="PreviousTransform2D"/>,
    /// so an interpolated entity jumps instead of smearing across the next frames.
    /// </summary>
    /// <remarks>
    /// Use it for any discontinuous move: spawning at a position, respawning, or after reparenting
    /// (see the remarks on <see cref="TransformExtensions"/>).
    /// </remarks>
    /// <returns>The same entity, for chaining.</returns>
    public static Entity Teleport(this Entity entity, Transform2D transform)
    {
        if (entity.HasComponent<Transform2D>())
            entity.GetComponent<Transform2D>() = transform;
        else
            entity.AddComponent(transform);
        if (entity.HasComponent<PreviousTransform2D>())
            entity.GetComponent<PreviousTransform2D>().Value = transform;
        return entity;
    }

    /// <summary>
    /// Sets (or adds) the entity's <see cref="Transform3D"/> and, if present, its <see cref="PreviousTransform3D"/>,
    /// so an interpolated entity jumps instead of smearing across the next frames.
    /// </summary>
    /// <remarks>
    /// Use it for any discontinuous move: spawning at a position, respawning, or after reparenting
    /// (see the remarks on <see cref="TransformExtensions"/>).
    /// </remarks>
    /// <returns>The same entity, for chaining.</returns>
    public static Entity Teleport(this Entity entity, Transform3D transform)
    {
        if (entity.HasComponent<Transform3D>())
            entity.GetComponent<Transform3D>() = transform;
        else
            entity.AddComponent(transform);
        if (entity.HasComponent<PreviousTransform3D>())
            entity.GetComponent<PreviousTransform3D>().Value = transform;
        return entity;
    }
}

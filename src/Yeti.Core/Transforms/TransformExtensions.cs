using Friflo.Engine.ECS;

namespace Yeti.Transforms;

/// <summary>Transform helpers for Friflo entities.</summary>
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

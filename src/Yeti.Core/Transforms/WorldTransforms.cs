using System.Numerics;

namespace Yeti.Transforms;

/// <summary>
/// World-space reads and moves for entities under a parent, such as prefab content under its linked instance's root.
/// They compose the parent chain's <see cref="Transform3D"/>/<see cref="Transform2D"/>s directly (Transform3D wins on an
/// entity with both, and an entity with neither counts as identity, as in transform propagation), so they are exact
/// inside <see cref="Phase.FixedUpdate"/> and on the frame an entity spawned, before <see cref="WorldMatrix"/> is updated.
/// </summary>
/// <remarks>Each call walks the parent chain; no allocation.</remarks>
public static class WorldTransforms
{
    /// <summary>The world matrix of <paramref name="entity"/>'s parent chain: identity for a root.</summary>
    public static Matrix4x4 ParentWorldMatrix(this Entity entity)
    {
        var m = Matrix4x4.Identity;
        for (var p = entity.Parent; p.IsAlive; p = p.Parent)
            m *= LocalMatrix(p);
        return m;
    }

    /// <summary>The entity's own world matrix, computed now from its transform and its parents' (see the class remarks).</summary>
    public static Matrix4x4 ComputeWorldMatrix(this Entity entity) => LocalMatrix(entity) * ParentWorldMatrix(entity);

    /// <summary>
    /// <see cref="ComputeWorldMatrix"/> of an entity with a transform; else its <see cref="WorldMatrix"/> as last written (by
    /// the game, or a system of its own), or identity.
    /// </summary>
    internal static Matrix4x4 WorldOf(Entity entity) =>
        entity.Has<Transform3D>() || entity.Has<Transform2D>() ? entity.ComputeWorldMatrix()
        : entity.TryGet<WorldMatrix>(out var world) ? world.Value : Matrix4x4.Identity;

    /// <summary>The entity's position in world space, computed now.</summary>
    public static Vector3 WorldPosition(this Entity entity) => ComputeWorldMatrix(entity).Translation;

    /// <summary>The entity's 2D position in world space (X and Y), computed now.</summary>
    public static Vector2 WorldPosition2D(this Entity entity)
    {
        var p = ComputeWorldMatrix(entity).Translation;
        return new Vector2(p.X, p.Y);
    }

    /// <summary>A point in the entity's local space, in world space.</summary>
    public static Vector2 LocalToWorld(this Entity entity, Vector2 local) => Vector2.Transform(local, ComputeWorldMatrix(entity));

    /// <summary>A point in the entity's local space, in world space.</summary>
    public static Vector3 LocalToWorld(this Entity entity, Vector3 local) => Vector3.Transform(local, ComputeWorldMatrix(entity));

    /// <summary>
    /// Moves the entity so it is at <paramref name="world"/> (Z is ignored for a 2D entity), through its parent's
    /// space, with <see cref="TransformExtensions.Teleport(Entity, Transform2D)"/>/<see cref="TransformExtensions.Teleport(Entity, Transform3D)"/>,
    /// so an interpolated entity jumps instead of smearing. Rotation and scale stay as they are.
    /// </summary>
    /// <returns>The same entity, for chaining.</returns>
    /// <exception cref="InvalidOperationException">The entity has no transform, or its parent chain can't be inverted (a zero scale).</exception>
    public static Entity TeleportToWorld(this Entity entity, Vector3 world)
    {
        if (!Matrix4x4.Invert(ParentWorldMatrix(entity), out var inverse))
            throw new InvalidOperationException($"Entity {entity.Id}'s parent chain has a zero scale; it has no position to move to.");
        var local = Vector3.Transform(world, inverse);
        if (entity.TryGet<Transform3D>(out var t3))
        {
            t3.Position = local;
            return entity.Teleport(t3);
        }
        if (entity.TryGet<Transform2D>(out var t2))
        {
            t2.Position = new Vector2(local.X, local.Y);
            return entity.Teleport(t2);
        }
        throw new InvalidOperationException($"Entity {entity.Id} has no Transform2D or Transform3D to move.");
    }

    /// <summary>Moves a 2D entity so it is at <paramref name="world"/>; see <see cref="TeleportToWorld(Entity, Vector3)"/>.</summary>
    public static Entity TeleportToWorld(this Entity entity, Vector2 world) => TeleportToWorld(entity, new Vector3(world, 0f));

    private static Matrix4x4 LocalMatrix(Entity e) =>
        e.TryGet<Transform3D>(out var t3) ? t3.ToMatrix()
        : e.TryGet<Transform2D>(out var t2) ? t2.ToMatrix()
        : Matrix4x4.Identity;
}

using System.Numerics;
using BepuPhysics;
using BepuPhysics.Collidables;
using BepuPhysics.Trees;
using Yeti.Surfaces;
using Yeti.Terrains;

namespace Yeti.Physics3D;

// M18 phase B: a sphere cast (camera collision, thick rays) and surface-material queries (footsteps, impacts).
public sealed partial class PhysicsWorld3D
{
    /// <summary>
    /// Sweeps a sphere of <paramref name="radius"/> from <paramref name="origin"/> along <paramref name="direction"/> and
    /// returns the first collider it touches: a thick ray, for camera collision, projectiles with a size, or line of sight.
    /// </summary>
    /// <param name="origin">The sphere's center at the start, in world space.</param>
    /// <param name="direction">The direction; need not be normalized.</param>
    /// <param name="distance">How far the center travels, in meters.</param>
    /// <param name="radius">The sphere's radius in meters (positive).</param>
    /// <param name="mask">Only colliders whose <see cref="Collider3D.Category"/> intersects this mask are hit.</param>
    /// <param name="hit">The first hit: <see cref="RaycastHit3D.Distance"/> is how far the center travelled before
    /// touching (so the sphere fits at <c>origin + direction * Distance</c>), <see cref="RaycastHit3D.Point"/> the contact.</param>
    /// <returns>True if something was hit.</returns>
    /// <remarks>
    /// Triggers are ignored, and so are colliders the sphere already overlaps at the start (it can move out of them).
    /// Terrains count. Allocates nothing.
    /// </remarks>
    public bool SphereCast(Vector3 origin, Vector3 direction, float distance, float radius, uint mask, out RaycastHit3D hit)
    {
        ThrowIfDisposed();
        hit = default;
        var len = direction.Length();
        if (!(len > 0f) || !(distance > 0f) || !(radius > 0f) || !float.IsFinite(len) || !float.IsFinite(distance)
            || !float.IsFinite(radius) || !IsFinite(origin))
            return false;
        var dir = direction / len;
        var handler = new SphereCastHandler(_state, mask, dir);
        // Bepu's convex-versus-mesh sweeps miss triangles on very short sweeps (D-058): sweep at least MinSweepLength
        // and ignore hits past the asked-for distance.
        _sim.Sweep(new Sphere(radius), new RigidPose(origin), new BodyVelocity(dir), MathF.Max(distance, MinSweepLength), _pool, ref handler);
        if (!handler.Hit || handler.T > distance || !TryGetEntity(handler.Collidable, out var entity)) return false;
        hit.Entity = entity;
        hit.Distance = handler.T;
        hit.Fraction = handler.T / distance;
        hit.Point = handler.Location;
        hit.Normal = handler.Normal;
        return true;
    }

    /// <summary>Sweeps a sphere against colliders in every category. See <see cref="SphereCast(Vector3, Vector3, float, float, uint, out RaycastHit3D)"/>.</summary>
    public bool SphereCast(Vector3 origin, Vector3 direction, float distance, float radius, out RaycastHit3D hit) =>
        SphereCast(origin, direction, distance, radius, uint.MaxValue, out hit);

    /// <summary>
    /// The <see cref="SurfaceMaterial"/> of whatever is under <paramref name="point"/>: a ray is cast straight down from
    /// <paramref name="probe"/> meters above it, <paramref name="probe"/> × 2 long, and the hit answers through
    /// <see cref="SurfaceOf"/>. <see cref="SurfaceMaterial.None"/> when nothing is hit or the hit has no material.
    /// </summary>
    /// <param name="point">Where to look, e.g. a foot.</param>
    /// <param name="probe">How far above and below the point to look, in meters. Default 0.5.</param>
    /// <param name="mask">Only colliders in these categories count (leave the character's own out). Default all.</param>
    /// <remarks>"Down" is the gravity direction (−Y when gravity is zero). Allocates nothing.</remarks>
    public SurfaceMaterial SurfaceAt(Vector3 point, float probe = 0.5f, uint mask = uint.MaxValue)
    {
        var down = Gravity.LengthSquared() > 1e-12f ? Vector3.Normalize(Gravity) : -Vector3.UnitY;
        probe = MathF.Max(probe, 1e-3f);
        return Raycast(point - down * probe, down, probe * 2f, mask, out var hit) ? SurfaceOf(hit) : default;
    }

    /// <summary>
    /// The <see cref="SurfaceMaterial"/> at a ray or sphere-cast hit: for a terrain, the most-weighted splat layer's
    /// <see cref="TerrainLayer.Surface"/> at the hit point; otherwise the hit entity's <see cref="ColliderSurface"/>
    /// (<see cref="SurfaceMaterial.None"/> without one).
    /// </summary>
    public SurfaceMaterial SurfaceOf(in RaycastHit3D hit)
    {
        var entity = hit.Entity;
        if (!entity.IsAlive) return default;
        if (entity.Has<Terrain>())
        {
            foreach (var t in _terrains)
                if (IsSame(t.Entity, entity))
                {
                    var local = hit.Point - t.Origin;
                    return t.Data.SurfaceAt(local.X, local.Z);
                }
        }
        return entity.TryGet<ColliderSurface>(out var surface) ? surface.Material : default;
    }

    /// <summary>The first approaching hit of a sphere cast; starting overlaps are skipped.</summary>
    private struct SphereCastHandler(BepuState state, uint mask, Vector3 direction) : ISweepHitHandler
    {
        public bool Hit;
        public float T;
        public Vector3 Normal;
        public Vector3 Location;
        public CollidableReference Collidable;

        public readonly bool AllowTest(CollidableReference collidable)
        {
            ref var info = ref state.Info[collidable];
            return !info.IsTrigger && (info.Category & mask) != 0;
        }

        public readonly bool AllowTest(CollidableReference collidable, int childIndex) => true;

        public void OnHit(ref float maximumT, float t, Vector3 hitLocation, Vector3 hitNormal, CollidableReference collidable)
        {
            if (t >= maximumT) return;
            var len = hitNormal.Length();
            if (!(len > 1e-9f) || !float.IsFinite(len)) return;
            var n = hitNormal / len;
            if (Vector3.Dot(n, direction) > 0f) n = -n;
            maximumT = t;
            Hit = true;
            T = t;
            Normal = n;
            Location = hitLocation;
            Collidable = collidable;
        }

        public readonly void OnHitAtZeroT(ref float maximumT, CollidableReference collidable) { }
    }
}

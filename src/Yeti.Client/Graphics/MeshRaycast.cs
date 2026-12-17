using System.Numerics;
using Raylib_cs;
using Yeti.Transforms;

namespace Yeti.Graphics;

/// <summary>
/// Casts rays against the triangles of every <see cref="MeshRenderer"/> and <see cref="ModelRenderer"/> (for the editor's
/// picking and placement; internal, reached through <c>InternalsVisibleTo</c>).
/// </summary>
/// <remarks>
/// Uses each entity's <see cref="RenderMatrix"/> (what is drawn) and culls with the transformed bounding sphere before
/// testing triangles with raylib's <c>GetRayCollisionMesh</c>. That reads the CPU copy of the vertex data, which raylib
/// keeps for every Yeti mesh: primitives (<c>GenMesh*</c>), <see cref="Meshes.Create"/> meshes (uploaded without freeing
/// the CPU arrays) and models (<c>LoadModel</c>); it is only freed when the mesh is unloaded. Triangles are hit from both
/// sides. Not for per-frame gameplay use: it walks every renderer and allocates nothing, but it is O(triangles hit by the
/// sphere test).
/// </remarks>
internal sealed class MeshRaycast(World world, Meshes meshes, Models models)
{
    private readonly Query<RenderMatrix, MeshRenderer> _meshRenderers = world.Query<RenderMatrix, MeshRenderer>();
    private readonly Query<RenderMatrix, ModelRenderer> _modelRenderers = world.Query<RenderMatrix, ModelRenderer>();

    /// <summary>A ray hit: the entity, the distance along the (normalized) ray, the point and the surface normal.</summary>
    public struct Hit
    {
        public Entity Entity;
        public float Distance;
        public Vector3 Point;
        public Vector3 Normal;
    }

    /// <summary>
    /// The nearest triangle hit by the ray within <paramref name="maxDistance"/>. Entities in the subtree of
    /// <paramref name="ignoreRoot"/> (if alive) are skipped, e.g. an object being placed.
    /// </summary>
    public bool Raycast(Vector3 origin, Vector3 direction, float maxDistance, out Hit hit, Entity ignoreRoot = default)
    {
        hit = default;
        if (direction.LengthSquared() < 1e-12f) return false;
        direction = Vector3.Normalize(direction);
        var ray = new Ray(origin, direction);
        var best = maxDistance;
        var found = false;

        foreach (var chunk in _meshRenderers.Chunks)
        {
            var matrices = chunk.Span1;
            var renderers = chunk.Span2;
            for (var i = 0; i < chunk.Length; i++)
            {
                if (!meshes.TryGet(renderers[i].Mesh.Id, out var native, out var bounds)) continue;
                var m = matrices[i].Value;
                if (!SphereHit(origin, direction, Vector3.Transform(bounds.Center, m), bounds.Radius * RenderQueue3D.MaxScale(m), best)) continue;
                var entity = chunk.Entities[i];
                if (Ignored(entity, ignoreRoot)) continue;
                Test(Raylib.GetRayCollisionMesh(ray, native, Matrix4x4.Transpose(m)), entity, ref hit, ref best, ref found);
            }
        }

        foreach (var chunk in _modelRenderers.Chunks)
        {
            var matrices = chunk.Span1;
            var renderers = chunk.Span2;
            for (var i = 0; i < chunk.Length; i++)
            {
                if (!models.TryGet(renderers[i].Model.Id, out var asset)) continue;
                var m = matrices[i].Value;
                if (!SphereHit(origin, direction, Vector3.Transform(asset.Bounds.Center, m), asset.Bounds.Radius * RenderQueue3D.MaxScale(m), best)) continue;
                var entity = chunk.Entities[i];
                if (Ignored(entity, ignoreRoot)) continue;
                var transform = Matrix4x4.Transpose(asset.Transform * m);
                unsafe
                {
                    var model = asset.Native;
                    for (var k = 0; k < model.MeshCount; k++)
                        Test(Raylib.GetRayCollisionMesh(ray, model.Meshes[k], transform), entity, ref hit, ref best, ref found);
                }
            }
        }
        return found;
    }

    private static void Test(RayCollision c, Entity entity, ref Hit hit, ref float best, ref bool found)
    {
        if (!c.Hit || c.Distance < 0 || c.Distance >= best) return;
        best = c.Distance;
        found = true;
        hit = new Hit { Entity = entity, Distance = c.Distance, Point = c.Point, Normal = c.Normal };
    }

    private static bool Ignored(Entity entity, Entity root)
    {
        if (!root.IsAlive) return false;
        for (var e = entity; e.IsAlive; e = e.Parent)
            if (e == root) return true;
        return false;
    }

    /// <summary>Whether the ray meets the sphere closer than <paramref name="maxDistance"/> (or starts inside it).</summary>
    private static bool SphereHit(Vector3 origin, Vector3 direction, Vector3 center, float radius, float maxDistance)
    {
        var oc = origin - center;
        var b = Vector3.Dot(oc, direction);
        var c = oc.LengthSquared() - radius * radius;
        if (c <= 0) return true; // inside
        if (b > 0) return false; // in front of the origin's back
        var disc = b * b - c;
        return disc >= 0 && -b - MathF.Sqrt(disc) < maxDistance;
    }
}

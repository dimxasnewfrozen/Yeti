using System.Numerics;
using Yeti.Backend;
using Yeti.Transforms;

namespace Yeti.Graphics;

/// <summary>
/// Casts rays against the triangles of every <see cref="MeshRenderer"/> and <see cref="ModelRenderer"/> (for the editor's
/// picking and placement; internal, reached through <c>InternalsVisibleTo</c>).
/// </summary>
/// <remarks>
/// Uses each entity's <see cref="RenderMatrix"/> (what is drawn) and culls with the transformed bounding sphere before
/// testing triangles (a port of raylib's <c>GetRayCollisionMesh</c>). That reads the CPU copy of the vertex
/// data every Yeti mesh keeps (<see cref="MeshData"/>): primitives, <see cref="Meshes.Create"/> meshes and models.
/// Triangles are hit from both sides. Not for per-frame gameplay use: it walks every renderer and allocates nothing,
/// but it is O(triangles hit by the sphere test).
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

        /// <summary>For a model, which of its meshes.</summary>
        public int Mesh;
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
                Test(RayMesh(origin, direction, native, Matrix4x4.Transpose(m)), entity, 0, ref hit, ref best, ref found);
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
                var model = asset.Native;
                for (var k = 0; k < model.MeshCount; k++)
                    Test(RayMesh(origin, direction, model.Meshes[k], transform), entity, k, ref hit, ref best, ref found);
            }
        }
        return found;
    }

    /// <summary>A ray's nearest hit on a mesh (raylib's <c>RayCollision</c>).</summary>
    internal readonly record struct Collision(bool Hit, float Distance, Vector3 Point, Vector3 Normal);

    /// <summary>
    /// raylib's <c>GetRayCollisionMesh</c>: the nearest triangle of <paramref name="mesh"/>'s CPU positions (indexed or
    /// not), each corner transformed by <paramref name="transform"/> (raylib order), hit by the ray.
    /// </summary>
    internal static Collision RayMesh(Vector3 position, Vector3 direction, MeshData mesh, in Matrix4x4 transform)
    {
        var collision = default(Collision);
        var vertices = mesh.Vertices;
        if (vertices == null) return collision;
        var indices = mesh.Indices;
        for (var i = 0; i < mesh.TriangleCount; i++)
        {
            int ia, ib, ic;
            if (indices != null)
            {
                ia = indices[i * 3];
                ib = indices[i * 3 + 1];
                ic = indices[i * 3 + 2];
            }
            else
            {
                ia = i * 3;
                ib = i * 3 + 1;
                ic = i * 3 + 2;
            }
            var a = CpuSkinning.Transform(Corner(vertices, ia), transform);
            var b = CpuSkinning.Transform(Corner(vertices, ib), transform);
            var c = CpuSkinning.Transform(Corner(vertices, ic), transform);
            var hit = RayTriangle(position, direction, a, b, c);
            if (hit.Hit && (!collision.Hit || collision.Distance > hit.Distance)) collision = hit; // the closest
        }
        return collision;
    }

    private static Vector3 Corner(float[] vertices, int index) => new(vertices[index * 3], vertices[index * 3 + 1], vertices[index * 3 + 2]);

    /// <summary>raylib's <c>GetRayCollisionTriangle</c> (Möller–Trumbore, both faces).</summary>
    internal static Collision RayTriangle(Vector3 position, Vector3 direction, Vector3 p1, Vector3 p2, Vector3 p3)
    {
        const float epsilon = 0.000001f;
        var edge1 = p2 - p1;
        var edge2 = p3 - p1;
        var p = Vector3.Cross(direction, edge2);
        var det = Vector3.Dot(edge1, p);
        if (det > -epsilon && det < epsilon) return default; // parallel to the triangle's plane
        var invDet = 1.0f / det;
        var tv = position - p1;
        var u = Vector3.Dot(tv, p) * invDet;
        if (u < 0.0f || u > 1.0f) return default;
        var q = Vector3.Cross(tv, edge1);
        var v = Vector3.Dot(direction, q) * invDet;
        if (v < 0.0f || u + v > 1.0f) return default;
        var t = Vector3.Dot(edge2, q) * invDet;
        if (!(t > epsilon)) return default;
        var normal = Vector3.Cross(edge1, edge2);
        var length = normal.Length();
        if (length != 0.0f) normal *= 1.0f / length;
        return new Collision(true, t, position + direction * t, normal);
    }

    private static void Test(Collision c, Entity entity, int mesh, ref Hit hit, ref float best, ref bool found)
    {
        if (!c.Hit || c.Distance < 0 || c.Distance >= best) return;
        best = c.Distance;
        found = true;
        hit = new Hit { Entity = entity, Distance = c.Distance, Point = c.Point, Normal = c.Normal, Mesh = mesh };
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

using System.Numerics;
using Yeti.Graphics;

namespace Yeti.Editor;

/// <summary>
/// A surface raycast an editor tool can paint or place onto: return the nearest hit of the ray within
/// <paramref name="maxDistance"/> (its distance along the normalized <paramref name="direction"/> and the surface normal
/// there), or false.
/// </summary>
public delegate bool EditorSurfaceRaycast(Vector3 origin, Vector3 direction, float maxDistance, out float distance, out Vector3 normal);

/// <summary>
/// The surfaces the editor's painting tools (the scatter brush) hit: the triangles of every <c>MeshRenderer</c> and
/// <c>ModelRenderer</c>, plus any raycast a game or package adds, such as a terrain's heightfield. A resource added by
/// <see cref="EditorPlugin"/>.
/// </summary>
/// <example>
/// <code>
/// #if DEBUG
/// app.Resources.Get&lt;Yeti.Editor.EditorSurfaces&gt;().Add((Vector3 o, Vector3 d, float max, out float t, out Vector3 n) => terrain.Raycast(o, d, max, out t, out n));
/// #endif
/// </code>
/// </example>
public sealed class EditorSurfaces
{
    private readonly List<EditorSurfaceRaycast> _hooks = [];
    private readonly MeshRaycast _meshes;

    internal EditorSurfaces(App app) =>
        _meshes = new MeshRaycast(app.World, app.Resources.Get<Meshes>(), app.Resources.Get<Models>());

    /// <summary>Whether mesh and model renderers count as surfaces. On by default.</summary>
    public bool IncludeMeshes { get; set; } = true;

    /// <summary>Adds a surface raycast (a terrain, a procedural surface).</summary>
    public void Add(EditorSurfaceRaycast raycast) => _hooks.Add(raycast ?? throw new ArgumentNullException(nameof(raycast)));

    /// <summary>Removes a raycast added with <see cref="Add"/>; false if it wasn't there.</summary>
    public bool Remove(EditorSurfaceRaycast raycast) => _hooks.Remove(raycast);

    /// <summary>The nearest surface the ray hits within <paramref name="maxDistance"/>: its point and normal.</summary>
    public bool Raycast(Vector3 origin, Vector3 direction, float maxDistance, out Vector3 point, out Vector3 normal)
    {
        point = normal = default;
        if (direction.LengthSquared() < 1e-12f) return false;
        direction = Vector3.Normalize(direction);
        var best = maxDistance;
        var found = false;
        if (IncludeMeshes && _meshes.Raycast(origin, direction, maxDistance, out var hit))
        {
            best = hit.Distance;
            normal = hit.Normal;
            found = true;
        }
        foreach (var hook in _hooks)
        {
            if (!hook(origin, direction, best, out var distance, out var n) || !(distance >= 0) || distance > best) continue;
            best = distance;
            normal = n;
            found = true;
        }
        if (!found) return false;
        point = origin + direction * best;
        if (normal.LengthSquared() > 1e-12f) normal = Vector3.Normalize(normal);
        if (Vector3.Dot(normal, direction) > 0) normal = -normal; // triangles are hit from both sides: face the ray
        return true;
    }
}

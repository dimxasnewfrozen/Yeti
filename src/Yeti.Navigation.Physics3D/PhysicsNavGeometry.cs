using System.Numerics;
using Yeti.Assets;
using Yeti.Physics3D;
using Yeti.Transforms;

namespace Yeti.Navigation.Physics3D;

/// <summary>
/// A navmesh geometry source that reads the physics level: every <see cref="RigidBody3D"/> entity of an included body
/// type with a non-trigger <see cref="Collider3D"/> becomes bake input (boxes, spheres, capsules, and the triangles of
/// <see cref="Shape3D.Mesh"/> and <see cref="Shape3D.ConvexHull"/> colliders' <see cref="CollisionMesh"/>es).
/// </summary>
/// <remarks>
/// Poses come from the entity's world transform with scale ignored, as physics does; mesh colliders are scaled by
/// <see cref="Collider3D.Size"/>. A mesh that hasn't loaded yet is skipped (wait for assets before baking). A convex
/// hull collider whose mesh has no triangles (a point cloud) is skipped too.
/// </remarks>
public sealed class PhysicsNavGeometrySource : INavGeometrySource
{
    private readonly AssetServer? _assets;

    /// <summary>Creates the source.</summary>
    /// <param name="assets">Where <see cref="CollisionMesh"/>es are loaded; null skips mesh colliders.</param>
    public PhysicsNavGeometrySource(AssetServer? assets) => _assets = assets;

    /// <summary>Include static bodies. Defaults to true.</summary>
    public bool IncludeStatic { get; set; } = true;

    /// <summary>Include kinematic bodies (as they stand at bake time). Defaults to false.</summary>
    public bool IncludeKinematic { get; set; }

    /// <summary>Include dynamic bodies (as they stand at bake time). Defaults to false.</summary>
    public bool IncludeDynamic { get; set; }

    /// <summary>Only colliders whose <see cref="Collider3D.Category"/> shares a bit with this mask are included. Defaults to all.</summary>
    public uint CategoryMask { get; set; } = uint.MaxValue;

    /// <summary>Segments around spheres and capsules. Defaults to 12.</summary>
    public int Segments { get; set; } = 12;

    /// <inheritdoc />
    public void Collect(World world, NavGeometry geometry)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(geometry);
        foreach (var chunk in world.Query<RigidBody3D, Collider3D, Transform3D>().Chunks)
        {
            var bodies = chunk.Span1;
            var colliders = chunk.Span2;
            var entities = chunk.Entities;
            for (var i = 0; i < bodies.Length; i++)
            {
                var include = bodies[i].Type switch
                {
                    BodyType3D.Static => IncludeStatic,
                    BodyType3D.Kinematic => IncludeKinematic,
                    _ => IncludeDynamic,
                };
                ref readonly var c = ref colliders[i];
                if (!include || c.IsTrigger || (c.Category & CategoryMask) == 0) continue;
                if (entities[i].Has<ScatterCollider>()) continue; // streamed scatter bodies: ScatterNavGeometrySource adds them all
                Add(geometry, entities[i], c);
            }
        }
    }

    private void Add(NavGeometry geometry, Entity entity, in Collider3D c) => Add(geometry, entity.ComputeWorldMatrix(), c);

    /// <summary>Adds collider <paramref name="c"/> at <paramref name="world"/> (scale ignored, as physics does).</summary>
    internal void Add(NavGeometry geometry, in Matrix4x4 world, in Collider3D c)
    {
        Matrix4x4.Decompose(world, out _, out var rot, out var pos);
        var local = c.Rotation == default ? Quaternion.Identity : Quaternion.Normalize(c.Rotation);
        var pose = Matrix4x4.CreateFromQuaternion(local) * Matrix4x4.CreateTranslation(c.Offset)
                   * Matrix4x4.CreateFromQuaternion(rot) * Matrix4x4.CreateTranslation(pos);
        switch (c.Shape)
        {
            case Shape3D.Box:
                geometry.AddBox(c.Size, pose);
                break;
            case Shape3D.Sphere:
                geometry.AddSphere(c.Radius, pose, Segments);
                break;
            case Shape3D.Capsule:
                geometry.AddCapsule(c.Radius, c.Height, pose, Segments);
                break;
            case Shape3D.Mesh:
            case Shape3D.ConvexHull:
                if (_assets == null || !c.Mesh.IsValid || !_assets.TryGet<CollisionMeshData>(c.Mesh.Id, out var mesh) || mesh.TriangleCount == 0) break;
                geometry.AddTriangles(mesh.Vertices, mesh.Indices, Matrix4x4.CreateScale(c.Size) * pose);
                break;
        }
    }
}

/// <summary>
/// Bakes navmeshes from physics colliders: adds a <see cref="PhysicsNavGeometrySource"/> and a
/// <see cref="ScatterNavGeometrySource"/> to the
/// <see cref="NavMesh3D"/>'s <see cref="NavMesh3D.Sources"/> at startup. Add it with <see cref="NavigationPlugin"/>
/// and <see cref="Physics3DPlugin"/>, in any order; it doesn't add them.
/// </summary>
public sealed class NavigationPhysics3DPlugin : IPlugin
{
    private readonly Action<PhysicsNavGeometrySource>? _configure;

    /// <summary>Creates the plugin with the default source (static bodies only).</summary>
    public NavigationPhysics3DPlugin() : this(null) { }

    /// <summary>Creates the plugin.</summary>
    /// <param name="configure">Adjusts the source (body types, category mask); null for defaults.</param>
    public NavigationPhysics3DPlugin(Action<PhysicsNavGeometrySource>? configure) => _configure = configure;

    /// <inheritdoc />
    public void Build(App app)
    {
        app.OnStartup(a =>
        {
            if (!a.Resources.TryGet<NavMesh3D>(out var mesh))
                throw new InvalidOperationException("NavigationPhysics3DPlugin needs NavigationPlugin: add app.AddPlugin<NavigationPlugin>() too.");
            var source = new PhysicsNavGeometrySource(a.Resources.TryGet<AssetServer>(out var assets) ? assets : null);
            _configure?.Invoke(source);
            mesh.Sources.Add(source);
            if (assets != null) mesh.Sources.Add(new ScatterNavGeometrySource(source, assets)); // M18: every scatter instance with a collider, streamed in or not
        });
    }
}

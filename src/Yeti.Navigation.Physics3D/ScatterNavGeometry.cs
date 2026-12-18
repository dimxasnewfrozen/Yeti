using System.Numerics;
using Yeti.Physics3D;
using Yeti.Scatter;
using Yeti.Transforms;

namespace Yeti.Navigation.Physics3D;

/// <summary>
/// A navmesh geometry source for scattered instances: every instance of every <see cref="ScatterColliders"/> entity
/// whose prototype has a collider is added (boxes, spheres, capsules and collision meshes, scaled by the instance),
/// whether or not its chunk currently has bodies streamed in. <see cref="NavigationPhysics3DPlugin"/> adds it next to
/// the <see cref="PhysicsNavGeometrySource"/>, which skips the streamed bodies so nothing is added twice.
/// </summary>
public sealed class ScatterNavGeometrySource : INavGeometrySource
{
    private readonly PhysicsNavGeometrySource _shapes;
    private readonly Yeti.Assets.AssetServer _assets;

    /// <summary>
    /// Creates the source: <paramref name="shapes"/> turns colliders into triangles (its segments and mesh loading),
    /// <paramref name="assets"/> holds the <c>.scatter</c> data.
    /// </summary>
    public ScatterNavGeometrySource(PhysicsNavGeometrySource shapes, Yeti.Assets.AssetServer assets)
    {
        _shapes = shapes ?? throw new ArgumentNullException(nameof(shapes));
        _assets = assets ?? throw new ArgumentNullException(nameof(assets));
    }

    /// <inheritdoc />
    public void Collect(World world, NavGeometry geometry)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(geometry);
        var assets = _assets;
        foreach (var chunk in world.Query<ScatterColliders, Transform3D>().Chunks)
        {
            var cs = chunk.Span1;
            for (var i = 0; i < chunk.Length; i++)
            {
                ref readonly var c = ref cs[i];
                if (c.Prototypes is not { Length: > 0 } prototypes || !c.Data.TryGet(assets, out var data)) continue;
                var field = chunk.Entities[i].ComputeWorldMatrix();
                foreach (var part in data.Chunks)
                    foreach (var instance in part.Instances)
                    {
                        if ((uint)instance.Prototype >= (uint)prototypes.Length) continue;
                        var collider = prototypes[instance.Prototype];
                        if (collider.IsTrigger || (!(collider.Radius > 0) && collider.Size == Vector3.Zero && !collider.Mesh.IsValid)) continue;
                        var world3 = instance.ToMatrix() * field;
                        Matrix4x4.Decompose(world3, out var scale, out _, out _);
                        var k = MathF.Max(scale.X, MathF.Max(scale.Y, scale.Z));
                        collider.Radius *= k;
                        collider.Height *= k;
                        collider.Size = collider.Mesh.IsValid ? collider.Size * scale : collider.Size * k;
                        collider.Offset *= k;
                        _shapes.Add(geometry, world3, collider);
                    }
            }
        }
    }
}

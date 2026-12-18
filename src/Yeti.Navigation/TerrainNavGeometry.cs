using System.Numerics;
using Yeti.Assets;
using Yeti.Terrains;

namespace Yeti.Navigation;

/// <summary>
/// A navmesh geometry source for heightfield terrains: every <see cref="Terrain"/> with <see cref="Terrain.Navigation"/>
/// set whose data is loaded becomes bake input, as the same triangles physics collides with. Added to
/// <see cref="NavMesh3D.Sources"/> by <see cref="NavigationPlugin"/> unless <see cref="NavigationConfig.IncludeTerrain"/>
/// is false. Needs no physics.
/// </summary>
public sealed class TerrainNavGeometrySource : INavGeometrySource
{
    private readonly AssetServer _assets;

    /// <summary>Creates the source.</summary>
    /// <param name="assets">Where terrain data is loaded.</param>
    public TerrainNavGeometrySource(AssetServer assets) => _assets = assets ?? throw new ArgumentNullException(nameof(assets));

    /// <summary>
    /// Use every n-th sample (1, the default, is every sample). Coarser input bakes faster; Recast voxelizes at
    /// <see cref="NavMeshSettings.CellSize"/> anyway, so steps finer than that add nothing.
    /// </summary>
    public int SampleStep { get; set; } = 1;

    /// <inheritdoc />
    public void Collect(World world, NavGeometry geometry)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(geometry);
        foreach (var chunk in world.Query<Terrain>().Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                ref readonly var terrain = ref chunk.Span1[i];
                if (!terrain.Navigation || !terrain.Data.TryGet(_assets, out var data)) continue;
                var step = Math.Max(1, SampleStep);
                var nx = (data.SamplesX - 1 + step - 1) / step;
                var nz = (data.SamplesZ - 1 + step - 1) / step;
                var vertices = new Vector3[(nx + 1) * (nz + 1)];
                var indices = new int[nx * nz * 6];
                var (v, n) = data.GetTriangles(0, 0, data.SamplesX - 1, data.SamplesZ - 1, vertices, indices, step);
                geometry.AddTriangles(vertices.AsSpan(0, v), indices.AsSpan(0, n), Matrix4x4.CreateTranslation(Terrain.GetOrigin(chunk.Entities[i])));
            }
    }
}

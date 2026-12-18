using System.Numerics;
using Yeti.Graphics;
using Yeti.Scatter;
using Yeti.Terrains;
using Yeti.Transforms;

namespace Yeti.Client.Tests;

/// <summary>
/// Window-free M18 integration of the three phase-A tracks: terrain chunks receive decals and obey per-layer cull
/// distances like any item, scatter obeys them per instance, and the terrain shader gets the hemispheric ambient.
/// </summary>
public class TerrainScatterIntegrationTests
{
    /// <summary>A 64 m flat terrain: 4 x 4 chunks of 16 m.</summary>
    private static TerrainData Flat() => new(65, 65, new Vector2(64), 50f, chunkSize: 16);

    private static RenderItem3D[] Chunks(Vector3 origin, int layer)
    {
        var queue = new RenderQueue3D();
        new TerrainKind().AddChunks(queue, 0, Flat(), origin, layer, castShadows: true);
        return queue.Items.ToArray();
    }

    [Fact]
    public void Terrain_chunks_receive_decals_by_default()
    {
        var terrain = Chunks(Vector3.Zero, new Terrain().RenderLayer);
        Assert.Equal(16, terrain.Length);
        Assert.All(terrain, i => Assert.True(i.CastShadows && !i.Transparent));

        // With the default receivers (every layer), every chunk draws before the decals; a character on its own layer
        // left out of the receivers draws after them.
        var decals = new Decals();
        var items = terrain.Append(new RenderItem3D { LayerBit = 1u << 5 }).ToArray();
        Assert.Equal(17, Renderer3D.PartitionByLayer(items, decals.ReceiverLayers));
        decals.ReceiverLayers = ~(1u << 5);
        var split = Renderer3D.PartitionByLayer(items, decals.ReceiverLayers);
        Assert.Equal(16, split);
        Assert.All(items[..split], i => Assert.Equal(1u, i.LayerBit));
    }

    [Fact]
    public void Layer_cull_distances_apply_to_terrain_chunks()
    {
        // The terrain spans x -32..32, z -64..0, in front of a camera 10 m up looking down -Z.
        var terrain = Chunks(new Vector3(-32, 0, -64), layer: 2);
        var eye = new Transform3D(new Vector3(0, 10, 0)).ToMatrix();
        int Count(float[]? distances)
        {
            var view = CameraView.From3D(default, new Camera3D { Far = 500, LayerCullDistances = distances }, eye, 800, 600);
            var frustum = Frustum.From(view.ViewProjection);
            return terrain.Count(i => Renderer3D.Visible(i, view, frustum));
        }
        var all = Count(null);
        Assert.True(all >= 8, $"{all} chunks in view");
        var distances = new float[3];
        distances[2] = 25f;
        var near = Count(distances);
        Assert.InRange(near, 1, all - 1);
        distances[2] = 0f; // 0: no limit
        Assert.Equal(all, Count(distances));
    }

    [Fact]
    public void Layer_cull_distances_apply_to_scatter_instances()
    {
        var view = CameraView.From3D(default, new Camera3D { Far = 500 }, new Transform3D(Vector3.Zero).ToMatrix(), 800, 600);
        var frustum = Frustum.From(view.ViewProjection);
        ScatterInstance[] instances =
        [
            new(new Vector3(0, 0, -10), Quaternion.Identity, 1, 0),
            new(new Vector3(0, 0, -40), Quaternion.Identity, 1, 0),
            new(new Vector3(0, 0, -80), Quaternion.Identity, 1, 0),
        ];
        var matrices = instances.Select(i => i.ToMatrix()).ToArray();
        ScatterBounds[] prototypes = [new ScatterBounds { Valid = true, Radius = 1, DrawDistanceSquared = float.PositiveInfinity, CastShadows = true }];
        var visible = new int[4];
        var distances = new float[4];
        distances[2] = 30f;

        // One chunk holds all three: the chunk passes the renderer's test, so the instances are checked one by one.
        var n = ScatterCulling.Cull(instances, matrices, Matrix4x4.Identity, true, 1, prototypes, frustum, Vector3.Zero, false, visible, distances, 1u << 2);
        Assert.Equal([0], visible[..n]);
        n = ScatterCulling.Cull(instances, matrices, Matrix4x4.Identity, true, 1, prototypes, frustum, Vector3.Zero, true, visible, distances, 1u << 2);
        Assert.Equal([0], visible[..n]); // the shadow pass culls the same way
        n = ScatterCulling.Cull(instances, matrices, Matrix4x4.Identity, true, 1, prototypes, frustum, Vector3.Zero, false, visible, distances, 1u << 1);
        Assert.Equal([0, 1, 2], visible[..n]); // another layer: no limit

        // The LOD view carries the camera's distances to the scatter kind.
        var lodView = new LodView();
        lodView.Begin(CameraView.From3D(default, new Camera3D { LayerCullDistances = distances }, Matrix4x4.Identity, 800, 600));
        Assert.Same(distances, lodView.LayerCullDistances);
    }

    [Fact]
    public void The_terrain_shader_gets_the_hemispheric_ambient()
    {
        var frag = LitShader.Preprocess(LitShader.ReadResource("terrain.frag"), "");
        Assert.Contains("uniform vec3 ambientGround", frag);
        Assert.Contains("yetiLight(", frag);
    }
}

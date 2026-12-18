using System.Numerics;
using Yeti.Assets;
using Yeti.Terrains;
using Yeti.Transforms;
using static Yeti.Physics3D.Tests.Kit3D;

namespace Yeti.Physics3D.Tests;

/// <summary>M18: terrain collision (static mesh chunks from the heightmap), rebuilds after edits, controllers on slopes.</summary>
public class TerrainCollisionTests
{
    /// <summary>A 64 m flat terrain (65 x 65 samples, 16-cell chunks: 4 x 4 chunks) with its corner at the origin, shaped by <paramref name="shape"/>.</summary>
    private static (Entity Terrain, TerrainData Data) Terrain(App app, Func<float, float, float>? shape = null)
    {
        var assets = app.Resources.Get<AssetServer>();
        var handle = TerrainAsset.LoadNow(assets, "yeti:terrain/flat?samples=65&size=64&chunk=16&height=100");
        Assert.True(handle.TryGet(assets, out var data));
        if (shape != null)
        {
            for (var z = 0; z < 65; z++)
                for (var x = 0; x < 65; x++)
                    data.SetHeight(x, z, shape(x, z));
            data.MarkHeightsChanged();
        }
        return (app.World.CreateEntity(new Transform3D(Vector3.Zero), new Terrain(handle)), data);
    }

    [Fact]
    public void Terrain_chunks_collide_and_only_edited_chunks_rebuild()
    {
        var app = NewApp();
        var (terrain, data) = Terrain(app);
        app.Step();
        var physics = app.Physics();
        Assert.Equal(16, physics.TerrainChunkCount);
        var builds = physics.TerrainChunkBuilds;

        Assert.True(physics.Raycast(new Vector3(10, 20, 10), -Vector3.UnitY, 50, out var hit));
        Assert.Equal(terrain, hit.Entity);
        Assert.Equal(0f, hit.Point.Y, 3);
        Assert.True(hit.Normal.Y > 0.99f);

        // Raise a bump inside chunk (0, 0): only that chunk is rebuilt, and rays see the new surface.
        var changed = TerrainBrushes.Sculpt(data, new Vector2(8, 8), new TerrainBrush(3, 0.5f), TerrainSculpt.Raise, 2f);
        Assert.False(changed.IsEmpty);
        app.Step();
        Assert.Equal(builds + 1, physics.TerrainChunkBuilds);
        Assert.Equal(16, physics.TerrainChunkCount);
        Assert.True(physics.Raycast(new Vector3(8, 20, 8), -Vector3.UnitY, 50, out hit));
        Assert.Equal(2f, hit.Point.Y, 2);
        Assert.Equal(data.SampleHeight(8, 8), hit.Point.Y, 3);
        Assert.True(physics.Raycast(new Vector3(40, 20, 40), -Vector3.UnitY, 50, out hit));
        Assert.Equal(0f, hit.Point.Y, 3);

        // Collision off: the chunks go away.
        terrain.Get<Terrain>().Collision = false;
        app.Step();
        Assert.Equal(0, physics.TerrainChunkCount);
        Assert.False(physics.Raycast(new Vector3(10, 20, 10), -Vector3.UnitY, 50, uint.MaxValue, out hit) && hit.Entity == terrain);
        app.Shutdown();
    }

    [Fact]
    public void Bodies_rest_on_terrain_and_follow_a_moved_terrain()
    {
        var app = NewApp();
        var (terrain, data) = Terrain(app, (x, z) => 5f);
        var box = app.Cube(new Vector3(20, 8, 20));
        app.Step(180);
        Assert.InRange(box.Pos().Y, 5.4f, 5.6f);
        // Lowering the ground under a resting box wakes it, and it falls onto the new surface.
        TerrainBrushes.Sculpt(data, new Vector2(20, 20), new TerrainBrush(4, 0), TerrainSculpt.Lower, 1f);
        app.Step(120);
        Assert.InRange(box.Pos().Y, 4.4f, 4.6f);
        Assert.Equal(4f, data.SampleHeight(20, 20), 3);
        // Moving the terrain entity rebuilds its colliders at the new place.
        terrain.Get<Transform3D>().Position = new Vector3(0, -2, 0);
        app.Step(180);
        Assert.InRange(box.Pos().Y, 2.4f, 2.6f);
        Assert.Equal(64, data.Size.X);
        app.Shutdown();
    }

    [Fact]
    public void A_controller_walks_up_a_terrain_slope_and_is_stopped_by_a_cliff()
    {
        var app = NewApp();
        var tan20 = MathF.Tan(20f * MathF.PI / 180f);
        // Flat until x = 20, a 20-degree slope up to x = 44, then a 70-degree cliff from x = 50.
        var (terrain, _) = Terrain(app, (x, _) => MathF.Max(0f, MathF.Min(x, 44) - 20) * tan20 + MathF.Max(0f, x - 50) * MathF.Tan(70f * MathF.PI / 180f));
        var player = app.World.CreateEntity(new Transform3D(new Vector3(10, 1.1f, 32)), new CharacterController3D());
        app.Step();
        var physics = app.Physics();
        var velocity = Vector3.Zero;
        CharacterControllerState3D state = default;
        for (var i = 0; i < 60 * 14; i++)
        {
            app.Step();
            player.TryGet(out state);
            velocity.X = 3f;
            velocity.Y = state.IsGrounded ? -1f : velocity.Y - 9.81f / 60f;
            physics.Move(player, velocity / 60f);
            if (i == 60 * 8)
            {
                // Halfway up the slope: grounded on the terrain, at the terrain's height.
                var p = player.Pos();
                Assert.True(p.X is > 28 and < 44, $"x {p.X}");
                Assert.True(state.IsGrounded);
                Assert.Equal(terrain, state.GroundEntity);
                Assert.InRange(p.Y - 1f, (p.X - 20) * tan20 - 0.15f, (p.X - 20) * tan20 + 0.15f);
            }
        }
        // It went over the top and stopped at the foot of the cliff.
        Assert.InRange(player.Pos().X, 47f, 51f);
        Assert.True(player.Pos().Y < 24 * tan20 + 2f);
        app.Shutdown();
    }

    [Fact]
    public void A_character_standing_on_terrain_does_not_fall_while_its_data_reloads()
    {
        var app = NewApp();
        var assets = app.Resources.Get<AssetServer>();
        var (terrain, _) = Terrain(app, (x, z) => 3f);
        var player = app.World.CreateEntity(new Transform3D(new Vector3(20, 4.1f, 20)), new CharacterController3D());
        var physics = app.Physics();
        var velocity = Vector3.Zero;
        void Walk(int steps)
        {
            for (var s = 0; s < steps; s++)
            {
                app.Step();
                player.TryGet(out CharacterControllerState3D state);
                velocity.Y = state.IsGrounded ? -1f : velocity.Y - 9.81f / 60f;
                physics.Move(player, velocity / 60f);
            }
        }
        Walk(30);
        Assert.InRange(player.Pos().Y, 3.9f, 4.1f);
        var handle = terrain.Get<Terrain>().Data;

        // Unloaded (a reload or refresh in progress): the data is gone, but the colliders built from it stay.
        assets.UnloadAll<TerrainData>();
        Assert.False(handle.TryGet(assets, out _));
        Walk(60);
        Assert.Equal(16, physics.TerrainChunkCount);
        Assert.InRange(player.Pos().Y, 3.9f, 4.1f);
        Assert.True(player.Get<CharacterControllerState3D>().IsGrounded);

        // Loaded again under the same id (the flat file, height 0 this time): rebuilt from the new data.
        Assert.Equal(handle.Id, TerrainAsset.LoadNow(assets, "yeti:terrain/flat?samples=65&size=64&chunk=16&height=100").Id);
        Walk(60);
        Assert.Equal(16, physics.TerrainChunkCount);
        Assert.InRange(player.Pos().Y, 0.9f, 1.1f);

        // Collision off, or the entity gone, still removes them.
        assets.UnloadAll<TerrainData>();
        terrain.Get<Terrain>().Collision = false;
        app.Step();
        Assert.Equal(0, physics.TerrainChunkCount);
        terrain.Get<Terrain>().Collision = true;
        TerrainAsset.LoadNow(assets, "yeti:terrain/flat?samples=65&size=64&chunk=16&height=100");
        app.Step();
        Assert.Equal(16, physics.TerrainChunkCount);
        assets.UnloadAll<TerrainData>();
        terrain.Delete();
        app.Step();
        Assert.Equal(0, physics.TerrainChunkCount);
        app.Shutdown();
    }
}

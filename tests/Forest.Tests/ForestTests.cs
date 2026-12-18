using System.Numerics;
using Forest;
using Yeti;
using Yeti.Combat;
using Yeti.Dialogue;
using Yeti.Scatter;
using Yeti.Testing;
using Yeti.Transforms;
using Xunit;

namespace Forest.Tests;

/// <summary>
/// The Forest slice's rules, headless, on its real level (samples/Forest/assets): the world generators, the quest from
/// the first word to the reward, server-side combat (attack windows from the punch clip's timing) and save/continue.
/// </summary>
public class ForestTests
{
    private static string Assets => Path.Combine(AppContext.BaseDirectory, "forest-assets");

    /// <summary>A server-like app on the level (timed attacks, no hit-stop) with <paramref name="drive"/> run in Update before the quest reacts.</summary>
    private static TestApp Level(Action<App, ForestGame>? drive = null)
    {
        var t = TestApp.Create(new TestAppOptions { AssetDirectory = Assets, HotReload = false }, app =>
        {
            app.AddPlugin(new ForestPlugin(new ForestConfig { TimedAttacks = true, HitStopSeconds = 0f }));
            // Dialogue events last one frame: whoever advances a conversation must run before the game reads them.
            if (drive != null) app.AddSystem(Phase.Update, new Yeti.Systems.ActionSystem(() => drive(app, app.Resources.Get<ForestGame>())), SystemOrder.Default - 40);
        });
        t.StepFixed(2);
        return t;
    }

    private static void Place(Entity player, Vector3 at, Vector3 facing)
    {
        player.Teleport(new Transform3D(at, Quaternion.CreateFromYawPitchRoll(MathF.Atan2(facing.X, facing.Z), 0, 0), player.Get<Transform3D>().Scale));
        player.Get<Player>().Velocity = Vector3.Zero;
    }

    [Fact]
    public void Generators_are_deterministic_flat_in_the_clearing_and_keep_trees_off_paths()
    {
        var a = ForestTerrain.Generate();
        var b = ForestTerrain.Generate();
        Assert.True(a.Heights.SequenceEqual(b.Heights));
        Assert.True(a.Splat.SequenceEqual(b.Splat));
        var corner = ForestLayout.TerrainCorner;
        foreach (var p in (Vector2[])[new(0, 0), new(10, -5), new(-15, 8)])
            Assert.Equal(ForestLayout.ClearingHeight, a.SampleHeight(p.X - corner.X, p.Y - corner.Z), 2);
        var forest = ForestScatter.Generate(a, corner);
        Assert.InRange(forest.Count, 1500, 6000);
        foreach (var chunk in forest.Chunks)
            foreach (var instance in chunk.Instances)
            {
                var xz = new Vector2(instance.Position.X, instance.Position.Z);
                Assert.True(xz.Length() > ForestLayout.ClearingRadius, $"an instance at {xz} is in the clearing");
                Assert.True(ForestTerrain.PathDistance(xz) > 3f, $"an instance at {xz} is on a path");
            }
        Assert.Equal(forest.Count, ForestScatter.Generate(b, corner).Count);
    }

    [Fact]
    public void The_quest_runs_headless_from_the_first_word_to_the_reward()
    {
        var choice = 0;
        using var t = Level((app, game) =>
        {
            // The headless stand-in for the dialogue box: read every line, pick the first option.
            if (game.Talk is not { IsActive: true } talk) return;
            if (talk.State == DialogueState.Choices) talk.Choose(choice);
            else if (talk.State == DialogueState.Line) talk.Advance();
        });
        var game = t.Get<ForestGame>();
        var vars = t.Get<DialogueRunner>().Variables;
        Assert.True(game.Player.IsAlive && game.Npc.IsAlive && game.Gear.IsAlive);
        // Characters were taken out of their linked prefab instances (a controller must be a root entity).
        Assert.Equal(0, t.World.Query<Transform3D, Yeti.Physics3D.CharacterController3D>().WithTag<Yeti.Scenes.SceneLinkContent>().Count);
        Assert.False(game.Player.Parent.IsAlive);

        void Use(Vector3 near, Entity target)
        {
            var at = target.WorldPosition();
            Place(game.Player, near, at - near);
            game.Player.Get<PlayerInput>().Interact = true;
            t.StepFixed(1);
            for (var i = 0; i < 120 && game.Talk != null; i++) t.Step();
        }

        // The gear can't be picked up before the quest.
        Assert.False(game.Gear.Get<Yeti.Interaction.Interactable>().Enabled);
        Use(game.Npc.WorldPosition() + new Vector3(0.5f, 0, 1.6f), game.Npc);
        Assert.Equal(1, Quest.Stage(vars));
        t.StepFixed(1);
        Assert.True(game.Gear.Get<Yeti.Interaction.Interactable>().Enabled);

        Use(game.Gear.WorldPosition() + new Vector3(-1f, 0, 1f), game.Gear);
        Assert.Equal(2, Quest.Stage(vars));
        Assert.Equal([Quest.GearItem], game.Inventory);
        Assert.False(game.Gear.IsAlive);

        Use(game.Npc.WorldPosition() + new Vector3(0.5f, 0, 1.6f), game.Npc);
        Assert.Equal(3, Quest.Stage(vars));
        Assert.Equal([Quest.RewardItem], game.Inventory);
    }

    [Fact]
    public void Server_punches_hit_on_the_clip_timing_until_an_enemy_falls_then_a_save_brings_the_level_back()
    {
        using var t = Level();
        var game = t.Get<ForestGame>();
        var feed = t.Get<CombatFeed>();
        var enemy = t.All<Enemy>().OrderBy(e => e.Get<SpawnedFrom>().Name).First();
        var enemyName = enemy.Get<SpawnedFrom>().Name;
        enemy.Get<Yeti.AI.BehaviourTreeRunner>().Enabled = false; // a passive target: this test is about the player's rules
        var at = enemy.WorldPosition();
        Place(game.Player, at + new Vector3(0, 0, 1.3f), -Vector3.UnitZ);

        for (var punch = 0; punch < 12 && !enemy.HasTag<Defeated>(); punch++)
        {
            game.Player.Get<PlayerInput>().Attack = true;
            t.StepFixed(60);
        }
        Assert.True(enemy.HasTag<Defeated>());
        Assert.Equal(0f, enemy.Get<Health>().Current);
        Assert.Equal(1, game.Defeats);
        Assert.InRange(feed.Count, 3, 6); // 80 health, about 24 a punch: one hit per window
        Assert.False(enemy.Get<Hurtbox>().Enabled);

        // Save, change things, load: the defeated enemy stays gone, the player and the clock come back.
        var playerAt = game.Player.WorldPosition();
        Assert.True(ForestSaves.Save(t.App));
        Place(game.Player, ForestLayout.PlayerSpawn, Vector3.UnitZ);
        Assert.True(ForestSaves.Load(t.App));
        t.StepFixed(2);
        Assert.True(game.Player.IsAlive);
        Assert.InRange(Vector3.Distance(game.Player.WorldPosition(), playerAt), 0f, 0.3f);
        var names = t.All<Enemy>().Select(e => e.Get<SpawnedFrom>().Name).ToList();
        Assert.DoesNotContain(enemyName, names);
        Assert.Single(names);
        Assert.All(t.All<Enemy>(), e => Assert.False(e.HasTag<Defeated>()));
    }
}

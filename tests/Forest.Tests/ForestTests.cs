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
        Placement.TeleportTo(player, at, MathF.Atan2(facing.X, facing.Z));
        player.Get<Player>().Velocity = Vector3.Zero;
    }

    [Fact]
    public void Each_enemy_walks_the_patrol_route_its_linked_instance_names()
    {
        // A per-instance value on linked prefabs (D-043 has no overrides): a PatrolRoute on each link root, saved per
        // instance in forest.scene.json and read by the prefab's NextWaypoint action.
        using var t = Level();
        var routes = t.All<Enemy>().ToDictionary(e => Placement.InstanceName(e)!, e => Placement.InstanceOf<PatrolRoute>(e, out var r) ? r.Index : -1);
        Assert.Equal(0, routes["Enemy A"]);
        Assert.Equal(1, routes["Enemy B"]);
        // Saving the level keeps each link root's component: per instance, next to its name and transform.
        var game = t.Get<ForestGame>();
        using (var stream = new MemoryStream())
        {
            t.Get<Yeti.Scenes.Scenes>().Save(t.World, stream, game.LevelRoots.ToArray());
            var json = System.Text.Encoding.UTF8.GetString(stream.ToArray());
            Assert.Contains("\"forest.patrol-route\": { \"Index\": 0 }", json);
            Assert.Contains("\"forest.patrol-route\": { \"Index\": 1 }", json);
            Assert.DoesNotContain("forest.enemy", json); // the prefab's content isn't copied into the level
        }
        t.StepFixed(30);
        var agents = t.Get<Yeti.AI.AIAgents>();
        foreach (var enemy in t.All<Enemy>())
        {
            var first = ForestLayout.PatrolRoutes[routes[Placement.InstanceName(enemy)!]];
            var target = agents.GetBlackboard(enemy).GetVector3("patrolPoint");
            Assert.Contains(first, p => Vector2.Distance(p, new Vector2(target.X, target.Z)) < 0.01f);
        }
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
        // The characters stay inside their linked prefab instances: controllers and navigation agents work as children (the player and two enemies).
        Assert.Equal(3, t.World.Query<Transform3D, Yeti.Physics3D.CharacterController3D>().WithTag<Yeti.Scenes.SceneLinkContent>().Count);
        Assert.True(game.Player.Parent.Has<Yeti.Scenes.SceneLink>());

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
        var enemy = t.All<Enemy>().OrderBy(e => Placement.InstanceName(e)).First();
        var enemyName = Placement.InstanceName(enemy);
        Assert.Equal("Enemy A", enemyName);
        Assert.True(enemy.Parent.Has<Yeti.Scenes.SceneLink>()); // the characters stay inside their linked instances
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
        var names = t.All<Enemy>().Select(Placement.InstanceName).ToList();
        Assert.DoesNotContain(enemyName, names);
        Assert.Single(names);
        Assert.All(t.All<Enemy>(), e => Assert.False(e.HasTag<Defeated>()));
    }
}

using System.Numerics;
using Xunit;
using Yeti.Input;
using Yeti.Scripting;
using Yeti.Testing;
using Yeti.Transforms;

namespace Yeti.Gameplay.Tests;

/// <summary>Counts what happens to its object.</summary>
public sealed class Witness : Script, IScriptHandler<Damaged>, IScriptHandler<Died>, IScriptHandler<PickedUp>
{
    public int Hurt, Deaths, Pickups;

    public void OnEvent(in Damaged e) => Hurt++;

    public void OnEvent(in Died e)
    {
        Deaths++;
        World.CreateEntity(new Name("Grave")); // the world can be changed here
    }

    public void OnEvent(in PickedUp e) => Pickups += e.Count;
}

public class HealthTests
{
    [Fact]
    public void Damage_kills_and_a_hit_protects_for_a_moment()
    {
        using var w = new World3D();
        var victim = w.Person(Vector3.Zero);
        victim.Add(new Health());
        var witness = w.App.Get<ScriptRunner>().Add<Witness>(victim);
        w.Run(0.1);
        var damage = w.App.Get<Damage>();
        damage.Deal(victim, 30);
        damage.Deal(victim, 30); // in the same moment
        w.App.StepFixed(1);
        Assert.Equal(70f, victim.Get<Health>().Current);
        w.Run(0.6);
        damage.Deal(victim, 500);
        w.App.StepFixed(1);
        Assert.True(victim.HasTag<Dead>());
        Assert.Equal((2, 1), (witness.Hurt, witness.Deaths));
        Assert.Single(w.App.FindAll("Grave"));
        damage.Heal(victim, 50); // too late
        w.Run(1.8);
        Assert.True(victim.IsAlive);
        Assert.True(victim.Get<Health>().IsDead);
        w.Run(0.4);
        Assert.False(victim.IsAlive); // disappeared after 2 s
    }

    [Fact]
    public void A_player_respawns_at_the_start_the_nearest_point_of_the_team_or_the_last_checkpoint()
    {
        using var w = new World3D();
        var player = w.Player(new Vector3(1, 0, 1));
        player.Add(new Health { AfterDeath = AfterDeath.Respawn, Delay = 0.5f });
        w.Run(0.1);
        var damage = w.App.Get<Damage>();
        player.TeleportToWorld(new Vector3(9, 0.02f, 9));
        damage.Kill(player);
        Assert.Equal(player, Assert.Single(w.Run<Respawned>(1)).Subject);
        Near(new Vector3(1, 0, 1));
        Assert.Equal((100f, false), (player.Get<Health>().Current, player.HasTag<Dead>()));

        w.World.CreateEntity(new Transform3D(new Vector3(5, 0, 0)), new RespawnPoint { Team = 2 }); // the enemies'
        w.World.CreateEntity(new Transform3D(new Vector3(-5, 0, 0)), new RespawnPoint { Team = 1 });
        damage.Kill(player);
        w.Run(1);
        Near(new Vector3(-5, 0, 0));

        var checkpoint = w.World.CreateEntity(new Transform3D(new Vector3(0, 0, 8)), new RespawnPoint { Checkpoint = true });
        player.TeleportToWorld(new Vector3(0, 0.02f, 8.5f));
        Assert.Equal(new CheckpointReached(player, checkpoint), Assert.Single(w.Run<CheckpointReached>(0.5))); // once
        player.TeleportToWorld(new Vector3(-6, 0.02f, 0));
        damage.Kill(player);
        w.Run(1);
        Near(new Vector3(0, 0, 8));

        void Near(Vector3 at) => Assert.True(Vector3.Distance(at, player.WorldPosition()) < 0.1f, player.WorldPosition().ToString());
    }

    [Fact]
    public void Falling_out_of_the_level_kills_even_right_after_a_hit()
    {
        using var w = new World3D(new GameplayConfig { FallLimit3D = -5 });
        var victim = w.Person(new Vector3(80, 0, 0)); // beside the floor
        victim.Add(new Health { InvulnerableTime = 100 });
        w.App.Get<Damage>().Deal(victim, 1);
        Assert.Equal(DamageCause.Fall, Assert.Single(w.Run<Died>(2)).Cause);
    }

    [Fact]
    public void Contact_damage_hurts_who_touches_it_but_not_its_own_team_and_pushes_them_away()
    {
        using var w = new World3D();
        var spikes = w.World.CreateEntity(new Transform3D(new Vector3(0, 0, 0)), new ContactDamage(), new Team(2));
        var friend = w.Person(new Vector3(0, 0, 0.5f), team: 2);
        friend.Add(new Health());
        var victim = w.Person(new Vector3(0.8f, 0, 0), team: 1);
        victim.Add(new Health { InvulnerableTime = 0f });
        var hits = w.Run<Damaged>(0.4);
        Assert.Equal((victim, spikes, 10f, DamageCause.Contact), (hits[0].Subject, hits[0].Other, hits[0].Amount, hits[0].Cause));
        Assert.Single(hits); // not every step
        Assert.True(victim.WorldPosition().X > 1f);
        Assert.Equal(100f, friend.Get<Health>().Current);
    }

    private sealed class Armour : DamageRules
    {
        public override float Amount(in DamageInfo hit, in Health health) => base.Amount(hit, health) * 0.5f;
    }

    [Fact]
    public void A_game_can_replace_the_damage_rule_switch_health_off_or_leave_it_out()
    {
        using var w = new World3D();
        w.App.Resources.Insert<DamageRules>(new Armour());
        var armoured = w.Person(Vector3.Zero);
        armoured.Add(new Health());
        var immortal = w.Person(new Vector3(5, 0, 0));
        immortal.Add(new Health { Enabled = false });
        w.App.StepFixed(1);
        w.App.Get<Damage>().Deal(armoured, 40);
        w.App.Get<Damage>().Deal(immortal, 40);
        w.App.StepFixed(1);
        Assert.Equal((80f, 100f), (armoured.Get<Health>().Current, immortal.Get<Health>().Current));

        using var none = new World3D(new GameplayConfig { Health = false });
        var untouched = none.Person(Vector3.Zero);
        untouched.Add(new Health());
        none.App.Get<Damage>().Deal(untouched, 40);
        none.App.StepFixed(2);
        Assert.Equal(100f, untouched.Get<Health>().Current);
        Assert.False(untouched.Has<HealthState>());
    }
}

public class AttackTests
{
    [Fact]
    public void A_melee_attack_hits_once_after_its_wind_up_and_holds_the_attacker_still()
    {
        using var w = new World3D();
        var player = w.Player(Vector3.Zero);
        player.Add(new MeleeAttack());
        var enemy = w.Person(new Vector3(0, 0, 1.2f), team: 2);
        enemy.Add(new Health { InvulnerableTime = 0f });
        w.Run(0.2);
        w.App.Input.SetVector("move", new Vector2(0, 1)).Tap("attack"); // +Z, towards it
        w.App.StepFixed(2);
        var at = player.WorldPosition();
        Assert.True(player.Get<AttackState>().IsAttacking);
        var hits = w.Run<Damaged>(0.4);
        var hit = Assert.Single(hits);
        Assert.Equal((enemy, player, 20f, DamageCause.Hit), (hit.Subject, hit.Other, hit.Amount, hit.Cause));
        Assert.Equal(at.Z, player.WorldPosition().Z, 2);
        Assert.True(enemy.WorldPosition().Z > 1.4f); // pushed
        w.Run(0.3);
        Assert.False(player.Get<AttackState>().IsAttacking);
        Assert.True(player.WorldPosition().Z > at.Z + 0.1f); // walks on
    }

    [Fact]
    public void Team_mates_are_not_hit_unless_friendly_fire_is_on()
    {
        foreach (var friendlyFire in (bool[])[false, true])
        {
            using var w = new World3D(new GameplayConfig { FriendlyFire = friendlyFire });
            var attacker = w.Person(Vector3.Zero, team: 1);
            attacker.Add(new MeleeAttack());
            var friend = w.Person(new Vector3(0, 0, 1.2f), team: 1);
            friend.Add(new Health());
            w.Run(0.1);
            attacker.Get<CharacterInput>().Attack = true;
            Assert.Equal(friendlyFire ? 1 : 0, w.Run<Damaged>(0.5).Count);
        }
    }

    [Fact]
    public void A_projectile_hurts_the_first_it_meets_and_stops_at_walls()
    {
        using var w = new World3D();
        var shooter = w.Person(Vector3.Zero, team: 1);
        shooter.Add(new ProjectileAttack { Speed = 60f }); // a metre a step: fast enough to jump over a body
        var friend = w.Person(new Vector3(0, 0, 2), team: 1);
        friend.Add(new Health());
        var enemy = w.Person(new Vector3(0, 0, 6), team: 2);
        enemy.Add(new Health { InvulnerableTime = 0f });
        w.Run(0.1);
        shooter.Get<CharacterInput>().Attack = true;
        var hit = Assert.Single(w.Run<Damaged>(0.4));
        Assert.Equal((enemy, shooter, 15f, DamageCause.Projectile), (hit.Subject, hit.Other, hit.Amount, hit.Cause));
        Assert.InRange(hit.Point.Z, 5.2f, 6f);
        w.App.AssertNone<Projectile>();

        w.Box(new Vector3(0, 1, 4), new Vector3(4, 4, 0.2f));
        w.Run(0.3);
        shooter.Get<CharacterInput>().Attack = true;
        var stop = Assert.Single(w.Run<ProjectileHit>(0.5));
        Assert.False(stop.Other.IsAlive);
        Assert.InRange(stop.Point.Z, 3.7f, 3.95f);
    }
}

public class ThingTests
{
    [Fact]
    public void Coins_are_collected_by_touch_and_counted()
    {
        using var w = new World3D();
        var player = w.Player(Vector3.Zero);
        var witness = w.App.Get<ScriptRunner>().Add<Witness>(player);
        for (var i = 1; i <= 3; i++) w.World.CreateEntity(new Transform3D(new Vector3(0, 0.5f, -i * 2)), new Pickup { Count = i });
        var enemy = w.Person(new Vector3(0, 0, -2)); // has no inventory: it takes nothing
        w.Run(0.1);
        Assert.True(enemy.IsAlive);
        w.App.AssertCount<Pickup>(3);
        enemy.Delete();
        w.App.Input.Press(Key.W).Press(Key.LeftShift);
        var picked = w.Run<PickedUp>(2);
        Assert.Equal([1, 3, 6], picked.Select(static p => p.Total));
        Assert.Equal(6, player.Get<Inventory>().Count("coin"));
        Assert.Equal(6, witness.Pickups);
        w.App.AssertNone<Pickup>();
    }

    [Fact]
    public void A_pickup_can_wait_for_a_press_heal_and_come_back()
    {
        using var w = new World3D();
        var player = w.Player(Vector3.Zero);
        player.Add(new Health { Current = 50 });
        var potion = w.World.CreateEntity(new Transform3D(new Vector3(0, 0, 0.5f)), new Pickup { Item = null, Heals = 30, PressToTake = true, Radius = 2, ComesBackAfter = 1 });
        w.Run(0.5);
        Assert.Equal(50f, player.Get<Health>().Current);
        w.App.Input.Tap(Key.E);
        w.Run(0.1);
        Assert.Equal(80f, player.Get<Health>().Current);
        Assert.True(potion.Get<Transform3D>().Scale.X < 0.01f);
        w.App.Input.Tap(Key.E);
        w.Run(0.5);
        Assert.Equal(80f, player.Get<Health>().Current); // it isn't there
        w.Run(0.6);
        Assert.Equal(1f, potion.Get<Transform3D>().Scale.X);
        w.App.Input.Tap(Key.E);
        w.Run(0.1);
        Assert.Equal(100f, player.Get<Health>().Current);
        w.Run(1.1);
        w.App.Input.Tap(Key.E);
        w.Run(0.1);
        Assert.False(potion.Has<PickupState>()); // full health leaves it
    }

    [Fact]
    public void Inventories_of_copies_are_their_own()
    {
        var a = new Inventory();
        a.Add("coin", 2);
        var b = a;
        b.Add("coin", 3);
        Assert.False(b.Remove("coin", 6));
        Assert.True(b.Remove("coin", 5));
        Assert.Equal((2, 0), (a.Count("coin"), b.Count("coin")));
    }

    [Fact]
    public void A_door_opens_for_the_player_with_the_key_and_closes_behind_them()
    {
        using var w = new World3D();
        var door = w.Box(new Vector3(0, 1.2f, -3), new Vector3(2, 2.4f, 0.2f), moves: true);
        door.Add(new Door { Key = "red key", UsesUpKey = true, StaysOpen = 0.5f });
        var player = w.Player(Vector3.Zero);
        w.Person(new Vector3(0, 0, -5)); // not a player
        var locked = Assert.Single(w.Run<DoorLocked>(1)); // said once
        Assert.Equal((door, player, "red key"), (locked.Subject, locked.Other, locked.Key));
        Assert.Equal(1.2f, door.WorldPosition().Y);

        player.Get<Inventory>().Add("red key");
        Assert.Equal(player, Assert.Single(w.Run<DoorOpened>(1)).Other);
        Assert.Equal(1.2f + 2.2f, door.WorldPosition().Y, 3);
        Assert.Equal(0, player.Get<Inventory>().Count("red key"));
        player.TeleportToWorld(new Vector3(0, 0.02f, 20));
        Assert.Single(w.Run<DoorClosed>(1.5));
        Assert.Equal(1.2f, door.WorldPosition().Y, 3);
        player.TeleportToWorld(new Vector3(0, 0.02f, 0));
        Assert.Single(w.Run<DoorOpened>(0.2)); // unlocked for good
    }

    [Fact]
    public void A_door_swings_around_its_hinge_when_used_or_told()
    {
        using var w = new World3D();
        var door = w.World.CreateEntity(new Transform3D(new Vector3(0, 1, -2)), new Door { OpensWhen = OpensWhen.Used, Slide = Vector3.Zero, Swing = 90, Hinge = new Vector3(-1, 0, 0), Closes = false });
        w.Player(Vector3.Zero);
        w.Run(0.1);
        w.App.Input.Tap(Key.E);
        w.Run(1);
        // The middle went a quarter circle around the edge at x = -1.
        Assert.True(Vector3.Distance(new Vector3(-1, 1, -3), door.WorldPosition()) < 0.01f, door.WorldPosition().ToString());
        w.App.Input.Tap(Key.E);
        w.Run(1);
        Assert.True(Vector3.Distance(new Vector3(0, 1, -2), door.WorldPosition()) < 0.01f, door.WorldPosition().ToString());
        Assert.True(Door.Open(door));
        w.Run(1);
        Assert.Equal(1f, door.Get<DoorState>().Openness);
    }

    [Fact]
    public void A_lift_carries_who_steps_on_it_up_and_comes_back_when_left()
    {
        using var w = new World3D();
        var lift = w.Box(new Vector3(0, 0.1f, 0), new Vector3(3, 0.2f, 3), moves: true);
        lift.Add(new MovingPlatform { Moves = PlatformMoves.WhenSteppedOn, Travel = new Vector3(0, 3, 0), Wait = 0.5f });
        w.Run(1);
        Assert.Equal(0.1f, lift.WorldPosition().Y);
        var player = w.Player(new Vector3(0, 0.2f, 0));
        var arrived = w.Run<PlatformArrived>(2.5);
        Assert.Equal(1, Assert.Single(arrived).Stop);
        Assert.InRange(player.WorldPosition().Y, 3.15f, 3.25f);
        w.Run(1);
        Assert.Equal(3.1f, lift.WorldPosition().Y, 3); // it waits while somebody is on it
        player.TeleportToWorld(new Vector3(10, 0.02f, 0));
        w.Run(2.5);
        Assert.Equal(0.1f, lift.WorldPosition().Y, 3);
    }

    [Fact]
    public void A_platform_follows_a_route_back_and_forth()
    {
        using var w = new World3D();
        var route = w.World.CreateEntity(new Transform3D(new Vector3(10, 0, 0)), new Route { Loops = false });
        for (var i = 0; i < 3; i++) route.AddChild(w.World.CreateEntity(new Transform3D(new Vector3(i, 5, 0))));
        w.World.CreateEntity(new Transform3D(new Vector3(10, 5, 0)), new MovingPlatform { Route = route, Speed = 10, Wait = 0 });
        Assert.Equal([1, 2, 1, 0, 1], w.Run<PlatformArrived>(1.2).Select(static a => a.Stop).Take(5));
    }

    [Fact]
    public void A_spawner_keeps_to_its_limit_and_total_and_says_when_a_wave_is_over()
    {
        using var w = new World3D();
        var prefab = w.App.LoadScene("rock.prefab.json", """{ "version": 1, "entities": [ { "id": 1, "parent": 0, "components": { "Yeti.Name": { "Value": "Rock" }, "Yeti.Transforms.Transform3D": {} } } ] }""");
        var spawner = w.World.CreateEntity(new Transform3D(new Vector3(0, 1, 0)), new Spawner { Prefab = prefab, Interval = 0.2f, Limit = 2, Total = 3 });
        spawner.AddChild(w.World.CreateEntity(new Transform3D(new Vector3(-4, 0, 0))));
        spawner.AddChild(w.World.CreateEntity(new Transform3D(new Vector3(4, 0, 0))));
        w.Run(2);
        var rocks = w.App.FindAll("Rock");
        Assert.Equal([-4f, 4f], rocks.Select(static r => r.WorldPosition().X).Order());
        rocks[0].Delete();
        w.Run(1);
        Assert.Equal(2, w.App.FindAll("Rock").Count); // the third and last
        Assert.Equal(3, spawner.Get<SpawnerState>().Made);
        foreach (var rock in w.App.FindAll("Rock")) rock.Delete();
        Assert.Single(w.Run<SpawnerFinished>(1));
        Assert.Empty(w.App.FindAll("Rock"));
    }

    [Fact]
    public void Behaviours_save_with_the_scene()
    {
        using var w = new World3D();
        var player = w.Player(Vector3.Zero);
        player.Get<Inventory>().Add("coin", 7);
        player.Add(new Health(40f));
        var json = w.App.SceneJson(null, player);
        Assert.Contains("yeti.gameplay.health", json);
        var copy = w.App.SpawnScene(json, "copy.scene.json");
        Assert.Equal((7, 40f, "jump"), (copy.Get<Inventory>().Count("coin"), copy.Get<Health>().Max, copy.Get<PlayerControl>().JumpAction));
    }

    [Fact]
    public void A_running_game_allocates_nothing()
    {
        using var w = new World3D();
        for (var i = 0; i < 8; i++)
        {
            var person = w.Person(new Vector3(i * 2, 0, 0), team: i % 2 + 1);
            person.Add(new Health(1e9f));
            person.Add(new MeleeAttack());
        }
        w.World.CreateEntity(new Transform3D(), new ContactDamage { Interval = 0.02f, Push = 0 });
        w.World.CreateEntity(new Transform3D(new Vector3(0, 5, 0)), new MovingPlatform());
        w.World.CreateEntity(new Transform3D(new Vector3(0, 9, 0)), new Door());
        w.Run(3);
        var app = w.App;
        Allocations.AssertNone(() => app.StepFixed(30));
    }
}

public class InputMapTests
{
    private const string Map = """
        { "type": "yeti.input-map", "version": 1, "data": {
          "StickDeadzone": 0.3,
          "Actions": [
            { "Name": "jump", "Kind": "Button", "Bindings": [ { "Kind": "Single", "Controls": ["Keyboard:J"], "Pad": -1 } ] },
            { "Name": "honk", "Kind": "Button", "DisplayName": "Horn", "Fixed": true, "Bindings": [ { "Kind": "Single", "Controls": ["Mouse:Middle"], "Pad": -1 }, { "Kind": "Single", "Controls": ["Keyboard:NoSuchKey"], "Pad": -1 } ] } ] } }
        """;

    [Fact]
    public void The_projects_input_file_is_used_and_missing_actions_get_the_standard_controls()
    {
        var files = new MemoryFileProvider(Path.GetFullPath("/yeti-input-test"));
        files.Write(InputMap.DefaultPath, Map);
        using var app = TestApp.Create(new TestAppOptions { Files = files }, static a => a.AddPlugin(new GameplayPlugin(new GameplayConfig())));
        app.Step();
        var actions = app.Get<InputActions>();
        Assert.Equal(0.3f, actions.StickDeadzone);
        Assert.Equal("Keyboard:J", Assert.Single(actions.Get("jump").Bindings).A.ToString());
        var honk = actions.Get("honk");
        Assert.Equal(("Horn", false, 1), (honk.DisplayName, honk.Rebindable, honk.BindingCount)); // the bad control is left out
        Assert.Equal(3, actions.Get("move").BindingCount);
        app.Input.Press(Key.J);
        app.Step();
        Assert.True(actions.Get("jump").IsDown);

        // The file's controls are the defaults a player's changes go on top of; editing the file changes them while it runs.
        actions.Get("jump").SetControl(0, 0, InputControl.Of(Key.K));
        actions.Get("jump").ResetBindings();
        Assert.Equal("Keyboard:J", actions.Get("jump").Bindings[0].A.ToString());
        files.Write(InputMap.DefaultPath, Map.Replace("Keyboard:J", "Keyboard:L"));
        app.Step().WaitForAssets();
        app.Step();
        Assert.Equal("Keyboard:L", actions.Get("jump").Bindings[0].A.ToString());
    }

    [Fact]
    public void A_map_of_a_games_actions_gives_them_back()
    {
        var actions = new InputActions();
        GameplayActions.AddMissing(actions);
        var again = new InputActions();
        InputMap.From(actions).ApplyTo(again);
        Assert.Equal(actions.All.Select(static a => (a.Name, a.Kind)), again.All.Select(static a => (a.Name, a.Kind)));
        foreach (var action in actions.All) Assert.Equal(action.Bindings, again.Get(action.Name).Bindings);
    }
}

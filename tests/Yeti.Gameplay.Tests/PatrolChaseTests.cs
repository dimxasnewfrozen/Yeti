using System.Numerics;
using Xunit;
using Yeti.Transforms;

namespace Yeti.Gameplay.Tests;

public class PatrolChaseTests
{
    private static Entity Guard(World3D w, Vector3 at, PatrolChase brain)
    {
        var guard = w.Person(at, new CharacterMover3D { RunSpeed = 3.5f }, team: 2);
        guard.Add(new Health(60f));
        guard.Add(new MeleeAttack { Damage = 10f });
        guard.Add(brain);
        return guard;
    }

    [Fact]
    public void It_walks_its_route_in_order()
    {
        using var w = new World3D(ai: true);
        var route = w.World.CreateEntity(new Transform3D(), new Route());
        Vector3[] points = [new(2, 0, 0), new(2, 0, 2), new(0, 0, 2)];
        foreach (var p in points) route.AddChild(w.World.CreateEntity(new Transform3D(p)));
        var guard = Guard(w, Vector3.Zero, new PatrolChase { Route = route, Wait = 0.1f });
        var visited = new List<int>();
        for (var i = 0; i < 60 * 6; i++)
        {
            w.App.StepFixed(1);
            var near = Array.FindIndex(points, p => Vector3.Distance(p, guard.WorldPosition()) < 0.35f);
            if (near >= 0 && (visited.Count == 0 || visited[^1] != near)) visited.Add(near);
        }
        Assert.Equal([0, 1, 2, 0], visited.Take(4));
    }

    [Fact]
    public void It_chases_whom_it_sees_attacks_and_goes_back_when_they_are_dead()
    {
        using var w = new World3D(ai: true);
        var guard = Guard(w, Vector3.Zero, new PatrolChase());
        var player = w.Player(new Vector3(0, 0, 8)); // in front of it
        player.Add(new Health(20f) { InvulnerableTime = 0f });
        var spotted = w.Run<TargetSpotted>(0.5);
        Assert.Equal(new TargetSpotted(guard, player), Assert.Single(spotted));
        var died = w.Run<Died>(6);
        Assert.Equal((player, guard), (Assert.Single(died).Subject, died[0].Other));
        w.Run(6);
        Assert.Equal(ChaseMode.Patrol, guard.Get<PatrolChaseState>().Mode);
        Assert.True(Vector3.Distance(guard.WorldPosition(), Vector3.Zero) < 0.5f, guard.WorldPosition().ToString());
        Assert.True(Facing.Of(guard).Z > 0.99f); // looking the way it did
    }

    [Fact]
    public void Walls_hide_and_it_gives_up_after_searching()
    {
        using var w = new World3D(ai: true);
        w.Box(new Vector3(0, 1.5f, 4), new Vector3(8, 3, 0.4f));
        var guard = Guard(w, Vector3.Zero, new PatrolChase { SearchTime = 1f });
        var player = w.Player(new Vector3(0, 0, 8));
        player.Add(new Health());
        Assert.Empty(w.Run<TargetSpotted>(1));

        player.TeleportToWorld(new Vector3(0, 0.02f, 3));
        w.Run(0.3);
        Assert.Equal(ChaseMode.Chase, guard.Get<PatrolChaseState>().Mode);
        player.TeleportToWorld(new Vector3(0, 0.02f, 20)); // gone behind the wall
        Assert.Equal(new TargetLost(guard, player), Assert.Single(w.Run<TargetLost>(5)));
    }

    [Fact]
    public void It_hears_running_steps_and_being_hit_from_behind()
    {
        using var w = new World3D(ai: true);
        var guard = Guard(w, Vector3.Zero, new PatrolChase());
        var player = w.Player(new Vector3(0, 0, -7)); // behind it
        player.Add(new Health());
        player.Add(new NoisySteps());
        player.Get<PlayerControl>().Enabled = false;
        w.Run(1);
        Assert.Equal(ChaseMode.Patrol, guard.Get<PatrolChaseState>().Mode);
        player.Remove<PlayerControl>();
        player.Get<CharacterInput>() = new CharacterInput { Move = new Vector2(1, 0), Run = true };
        Assert.Contains(new TargetSpotted(guard, player), w.Run<TargetSpotted>(0.8));

        var other = Guard(w, new Vector3(30, 0, 0), new PatrolChase());
        var sneak = w.Player(new Vector3(30, 0, -7));
        sneak.Add(new Health());
        w.Run(0.5);
        w.App.Get<Damage>().Deal(other, 5, sneak);
        Assert.Contains(new TargetSpotted(other, sneak), w.Run<TargetSpotted>(0.2));
    }

    private sealed class Peaceful : ChaseRules
    {
        public override bool IsTarget(Entity who, Entity target) => false;
    }

    [Fact]
    public void A_game_can_replace_whom_it_goes_for()
    {
        using var w = new World3D(ai: true);
        w.App.Resources.Insert<ChaseRules>(new Peaceful());
        Guard(w, Vector3.Zero, new PatrolChase());
        w.Player(new Vector3(0, 0, 4)).Add(new Health());
        Assert.Empty(w.Run<TargetSpotted>(1));
    }
}

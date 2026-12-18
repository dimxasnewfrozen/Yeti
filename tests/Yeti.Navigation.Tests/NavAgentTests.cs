using System.Numerics;
using Yeti.Navigation;
using Yeti.Navigation.Physics3D;
using Yeti.Physics3D;
using Yeti.Testing;
using Yeti.Transforms;
using static Yeti.Navigation.Tests.NavKit;

namespace Yeti.Navigation.Tests;

public class NavAgentTests
{
    private static TestApp App(NavigationConfig? config = null) =>
        TestApp.Create(app => app.AddPlugin(new NavigationPlugin(config)));

    private static Entity Agent3D(TestApp t, Vector3 from, Vector3 to)
    {
        var agent = new NavAgent { MovesTransform = true };
        agent.SetDestination(to);
        return t.World.CreateEntity(new Transform3D(from), agent);
    }

    [Fact]
    public void Agent_ReachesItsDestinationAroundTheWall()
    {
        using var t = App();
        t.Get<NavMesh3D>().Bake(WallLevel());
        var target = new Vector3(5, 0, -5);
        var e = Agent3D(t, new Vector3(-5, 0, -5), target);

        var maxZ = float.MinValue;
        var sawPathOnFirstStep = false;
        for (var i = 0; i < 60 * 20 && !e.Get<NavAgent>().Is(NavAgentStatus.Arrived); i++)
        {
            t.StepFixed(1);
            sawPathOnFirstStep |= i == 0 && e.Get<NavAgent>().Is(NavAgentStatus.HasPath);
            maxZ = MathF.Max(maxZ, e.Get<Transform3D>().Position.Z);
        }

        var a = e.Get<NavAgent>();
        Assert.True(a.Is(NavAgentStatus.Arrived), $"status {a.Status}");
        Assert.True(a.Is(NavAgentStatus.HasPath));
        Assert.True(HorizontalDistance(e.Get<Transform3D>().Position, target) <= a.StoppingDistance + 0.05f);
        Assert.True(maxZ > 6, "walked around the wall");
        Assert.True(sawPathOnFirstStep);
        t.StepFixed(30);
        Assert.True(e.Get<NavAgent>().DesiredVelocity.Length() < 0.05f, "stopped at the destination");
    }

    [Fact]
    public void Agent_UnderALinkRoot_WalksInWorldSpaceAndKeepsItsLocalTransform()
    {
        using var t = App();
        t.Get<NavMesh3D>().Bake(WallLevel());
        var target = new Vector3(5, 0, -5);
        // A placed, turned prefab instance with the agent inside, its destination in world space.
        var turn = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 1.1f);
        var root = t.World.CreateEntity(new Transform3D(new Vector3(-5, 0, -5)) { Rotation = turn });
        var agent = new NavAgent { MovesTransform = true, RotatesTransform = true };
        agent.SetDestination(target);
        var e = t.World.CreateEntity(new Transform3D(Vector3.Zero), agent);
        root.AddChild(e);
        for (var i = 0; i < 60 * 20 && !e.Get<NavAgent>().Is(NavAgentStatus.Arrived); i++) t.StepFixed(1);

        var a = e.Get<NavAgent>();
        Assert.True(a.Is(NavAgentStatus.Arrived), $"status {a.Status}");
        Assert.True(HorizontalDistance(e.WorldPosition(), target) <= a.StoppingDistance + 0.05f);
        Assert.Equal(new Vector3(-5, 0, -5), root.Get<Transform3D>().Position); // the root stays where it was placed
        // The facing written back is the world facing relative to the turned root.
        var worldFacing = Quaternion.Concatenate(e.Get<Transform3D>().Rotation, turn);
        var expected = Quaternion.CreateFromAxisAngle(Vector3.UnitY, a.Facing);
        Assert.True(MathF.Abs(Quaternion.Dot(worldFacing, expected)) > 0.9999f, $"facing {worldFacing} vs {expected}");
    }

    [Fact]
    public void Agent_ReportsFailedAndPartialPaths()
    {
        using var t = App();
        t.Get<NavMesh3D>().Bake(WallLevel());
        var island = Agent3D(t, new Vector3(-5, 0, -5), new Vector3(30, 0, 0));
        var nowhere = Agent3D(t, new Vector3(100, 0, 100), new Vector3(0, 0, 0));
        t.StepFixed(2);
        Assert.True(island.Get<NavAgent>().Is(NavAgentStatus.PartialPath));
        Assert.True(nowhere.Get<NavAgent>().Is(NavAgentStatus.PathFailed));
        Assert.Equal(Vector3.Zero, nowhere.Get<NavAgent>().DesiredVelocity);
    }

    [Fact]
    public void TwoAgents_AvoidEachOther()
    {
        static float MinDistance(bool avoidance)
        {
            using var t = App();
            t.Get<NavMesh3D>().Bake(OpenFloor());
            var a = new NavAgent { MovesTransform = true, Avoidance = avoidance };
            a.SetDestination(new Vector3(5, 0, 0));
            var b = new NavAgent { MovesTransform = true, Avoidance = avoidance };
            b.SetDestination(new Vector3(-5, 0, 0));
            var ea = t.World.CreateEntity(new Transform3D(new Vector3(-5, 0, 0.01f)), a);
            var eb = t.World.CreateEntity(new Transform3D(new Vector3(5, 0, -0.01f)), b);
            var min = float.MaxValue;
            for (var i = 0; i < 60 * 12; i++)
            {
                t.StepFixed(1);
                min = MathF.Min(min, HorizontalDistance(ea.Get<Transform3D>().Position, eb.Get<Transform3D>().Position));
            }
            Assert.True(ea.Get<NavAgent>().Is(NavAgentStatus.Arrived), $"a: {ea.Get<NavAgent>().Status} at {ea.Get<Transform3D>().Position}");
            Assert.True(eb.Get<NavAgent>().Is(NavAgentStatus.Arrived), $"b: {eb.Get<NavAgent>().Status} at {eb.Get<Transform3D>().Position}");
            return min;
        }

        Assert.True(MinDistance(avoidance: false) < 0.3f, "without avoidance they walk through each other");
        var avoided = MinDistance(avoidance: true);
        Assert.True(avoided > 0.8f, $"with avoidance they keep apart (closest {avoided} m, radii sum 1 m)");
    }

    /// <summary>The closest an avoiding agent walking from x = -5 to 5 comes to one standing at the origin.</summary>
    private static float ClosestPass(NavigationConfig config, bool standerAvoids, Action<TestApp>? extra = null)
    {
        using var t = App(config);
        t.Get<NavMesh3D>().Bake(OpenFloor());
        var stander = t.World.CreateEntity(new Transform3D(Vector3.Zero), new NavAgent { MovesTransform = true, Avoidance = standerAvoids });
        extra?.Invoke(t);
        var walker = new NavAgent { MovesTransform = true };
        walker.SetDestination(new Vector3(5, 0, 0));
        var e = t.World.CreateEntity(new Transform3D(new Vector3(-5, 0, 0.01f)), walker);
        var min = float.MaxValue;
        for (var i = 0; i < 60 * 8; i++)
        {
            t.StepFixed(1);
            min = MathF.Min(min, HorizontalDistance(e.Get<Transform3D>().Position, stander.Get<Transform3D>().Position));
        }
        Assert.True(e.Get<NavAgent>().Is(NavAgentStatus.Arrived), $"walker: {e.Get<NavAgent>().Status} at {e.Get<Transform3D>().Position}");
        return min;
    }

    [Fact]
    public void Agents_without_avoidance_are_still_avoided_by_the_others()
    {
        var closest = ClosestPass(new NavigationConfig(), standerAvoids: false);
        Assert.True(closest > 0.8f, $"walked {closest} m from an agent that doesn't avoid (radii sum 1 m)");
    }

    [Fact]
    public void Avoidance_considers_the_nearest_neighbours_not_the_first_found()
    {
        // One neighbour allowed, and a crowd of bystanders well within avoidance range behind the walker: it must still
        // pick the agent right in its way.
        var closest = ClosestPass(new NavigationConfig { AvoidanceMaxNeighbours = 1 }, standerAvoids: true, t =>
        {
            for (var k = 0; k < 6; k++)
                t.World.CreateEntity(new Transform3D(new Vector3(-8 + k * 0.4f, 0, k % 2 == 0 ? -3.5f : 3.5f)), new NavAgent());
        });
        Assert.True(closest > 0.8f, $"walked {closest} m from the agent in its way (radii sum 1 m)");
    }

    [Fact]
    public void An_agent_moving_its_transform_is_kept_on_polygons_its_filter_allows()
    {
        // A strip of "water" (x in -1..1) the agent's filter excludes; it stands just inside the strip's edge.
        var settings = new NavMeshSettings();
        settings.SetAreaFlags(5, 2);
        var g = OpenFloor();
        g.AddAreaBox(new Vector3(-1, -1, -10), new Vector3(1, 1, 10), 5);
        using var t = App();
        t.Get<NavMesh3D>().Bake(g, settings);
        t.Get<NavAgents>().Filters.Add(new NavQueryFilter { ExcludeFlags = 2 });
        var e = t.World.CreateEntity(new Transform3D(new Vector3(0.8f, 0, 0)), new NavAgent { MovesTransform = true, Filter = 0 });
        var unfiltered = t.World.CreateEntity(new Transform3D(new Vector3(0.8f, 0, 3)), new NavAgent { MovesTransform = true, Filter = -1 });
        t.StepFixed(2);
        Assert.True(e.Get<Transform3D>().Position.X > 0.95f, $"at {e.Get<Transform3D>().Position}: still on the excluded strip");
        Assert.InRange(unfiltered.Get<Transform3D>().Position.X, 0.75f, 0.85f); // water is fine without a filter
    }

    [Fact]
    public void Agent_SteadyStateDoesNotAllocate()
    {
        using var t = App(new NavigationConfig { RepathInterval = 0.25f });
        t.Get<NavMesh3D>().Bake(WallLevel());
        for (var i = 0; i < 6; i++)
            Agent3D(t, new Vector3(-8 + i, 0, -8), new Vector3(8 - i, 0, -8 + i));
        t.StepFixed(60); // warm up: slots, paths, buffers

        Allocations.AssertNone(() => t.StepFixed(120)); // steering, avoidance and periodic re-planning
    }

    [Fact]
    public void PathRequests_AreBudgetedPerStep()
    {
        using var t = App(new NavigationConfig { MaxPathRequestsPerStep = 2 });
        t.Get<NavMesh3D>().Bake(OpenFloor());
        var agents = new Entity[5];
        for (var i = 0; i < agents.Length; i++) agents[i] = Agent3D(t, new Vector3(-5, 0, i), new Vector3(5, 0, i));
        t.StepFixed(1);
        var pending = 0;
        foreach (var e in agents) pending += e.Get<NavAgent>().Is(NavAgentStatus.PathPending) ? 1 : 0;
        Assert.Equal(3, pending);
        t.StepFixed(2);
        Assert.All(agents, e => Assert.True(e.Get<NavAgent>().Is(NavAgentStatus.HasPath)));
        Assert.Equal(5, t.Get<NavAgents>().Count);

        var path = new Vector3[8];
        Assert.True(t.Get<NavAgents>().GetPath(agents[0], path) >= 2);
        var debug = new List<NavAgentDebugInfo>();
        Assert.Equal(5, t.Get<NavAgents>().GetDebugAgents(debug));
        agents[0].Delete();
        t.StepFixed(1);
        Assert.Equal(4, t.Get<NavAgents>().Count);
    }

    [Fact]
    public void Agent_CrossesOffMeshLinks()
    {
        using var t = App();
        var g = new NavGeometry();
        Floor(g, -2, 2, -2, 2);
        Floor(g, 4, 8, -2, 2);
        g.AddOffMeshLink(new NavOffMeshLink(new Vector3(1.4f, 0, 0), new Vector3(4.6f, 0, 0)));
        t.Get<NavMesh3D>().Bake(g);
        var e = Agent3D(t, Vector3.Zero, new Vector3(6, 0, 0));
        var sawLink = false;
        for (var i = 0; i < 60 * 6; i++)
        {
            t.StepFixed(1);
            sawLink |= e.Get<NavAgent>().Is(NavAgentStatus.OnOffMeshLink);
        }
        Assert.True(sawLink);
        Assert.True(e.Get<NavAgent>().Is(NavAgentStatus.Arrived));
    }

    [Fact]
    public void Agent2D_FollowsTheGrid()
    {
        using var t = App();
        var grid = t.Get<NavGrid2D>();
        grid.Resize(20, 20, new Vector2(16, 16));
        for (var y = 0; y < 15; y++) grid.SetWalkable(10, y, false);
        var agent = new NavAgent(speed: 120, radius: 6) { MovesTransform = true };
        var target = grid.CellCenter(17, 2);
        agent.SetDestination(target);
        var e = t.World.CreateEntity(new Transform2D(grid.CellCenter(2, 2)), agent);

        var maxY = 0f;
        for (var i = 0; i < 60 * 10 && !e.Get<NavAgent>().Is(NavAgentStatus.Arrived); i++)
        {
            t.StepFixed(1);
            var p = e.Get<Transform2D>().Position;
            maxY = MathF.Max(maxY, p.Y);
            var (cx, cy) = grid.WorldToCell(p);
            Assert.True(grid.IsWalkable(cx, cy), $"agent stepped into a blocked cell at {p}");
        }

        Assert.True(e.Get<NavAgent>().Is(NavAgentStatus.Arrived));
        Assert.True(Vector2.Distance(e.Get<Transform2D>().Position, target) < 3);
        Assert.True(maxY > 15 * 16, "walked around the wall's end");
        Assert.Equal(0, e.Get<NavAgent>().DesiredVelocity.Z);
    }

    [Fact]
    public void Obstacle_CarvesTheNavmeshAndHealsWhenRemoved()
    {
        using var t = App();
        var mesh = t.Get<NavMesh3D>();
        mesh.Bake(OpenFloor());
        var from = new Vector3(-5, 0, 0);
        var to = new Vector3(5, 0, 0);
        var corners = new Vector3[32];
        mesh.FindPath(from, to, corners, out var n);
        Assert.Equal(2, n);

        var door = t.World.CreateEntity(new Transform3D(new Vector3(0, 1, 0)), NavObstacle.Box(new Vector3(1, 2, 12)));
        t.Step();
        Assert.True(mesh.CompleteTileRebuilds(TimeSpan.FromSeconds(30)));
        Assert.Equal(NavPathStatus.Complete, mesh.FindPath(from, to, corners, out n));
        Assert.True(n > 2);
        var maxAbsZ = 0f;
        for (var i = 0; i < n; i++) maxAbsZ = MathF.Max(maxAbsZ, MathF.Abs(corners[i].Z));
        Assert.True(maxAbsZ > 6, "the path goes around the obstacle");

        door.Delete();
        t.Step();
        Assert.True(mesh.CompleteTileRebuilds(TimeSpan.FromSeconds(30)));
        mesh.FindPath(from, to, corners, out n);
        Assert.Equal(2, n);
    }

    [Fact]
    public void HeadlessServer_BakesFromPhysicsCollidersAndLinkComponents()
    {
        using var t = TestApp.Create(app => app
            .AddPlugin(new Physics3DPlugin())
            .AddPlugin(new NavigationPhysics3DPlugin())
            .AddPlugin(new NavigationPlugin()));
        t.World.CreateEntity(new Transform3D(new Vector3(0, -0.1f, 0)), RigidBody3D.Static, Collider3D.Box(new Vector3(20, 0.2f, 20)));
        t.World.CreateEntity(new Transform3D(new Vector3(0, 1, -2)), RigidBody3D.Static, Collider3D.Box(new Vector3(1, 2, 16)));
        t.World.CreateEntity(new Transform3D(new Vector3(3, 1, 3)), RigidBody3D.Dynamic, Collider3D.Sphere(0.5f)); // ignored
        t.World.CreateEntity(new Transform3D(new Vector3(30, -0.1f, 0)), RigidBody3D.Static, Collider3D.Box(new Vector3(4, 0.2f, 4)));
        t.World.CreateEntity(new Transform3D(new Vector3(9, 0, 0)), new NavOffMeshLink(Vector3.Zero, new Vector3(20, 0, 0)));
        var mesh = t.Get<NavMesh3D>();

        var job = mesh.BakeAsync();
        Assert.True(Wait(job.Task), job.Error);
        t.Step();

        Assert.True(mesh.IsReady);
        var corners = new Vector3[32];
        Assert.Equal(NavPathStatus.Complete, mesh.FindPath(new Vector3(-5, 0, -5), new Vector3(5, 0, -5), corners, out var n));
        var maxZ = float.MinValue;
        for (var i = 0; i < n; i++) maxZ = MathF.Max(maxZ, corners[i].Z);
        Assert.True(maxZ > 6);
        Assert.Equal(NavPathStatus.Complete, mesh.FindPath(new Vector3(5, 0, 0), new Vector3(30, 0, 0), corners, out _)); // via the link
        Assert.True(mesh.SamplePosition(new Vector3(3, 0, 3), 0.3f, out _), "the dynamic sphere doesn't carve the floor");
    }
}

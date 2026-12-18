using System.Numerics;
using Sandbox3D;
using Yeti.Navigation;
using Yeti.Testing;
using Yeti.Transforms;
using static Yeti.Navigation.Tests.NavKit;

namespace Yeti.Navigation.Tests;

/// <summary>
/// The Sandbox3D walkers' patrol (sample game code) picks the same points on the same steps whenever the navmesh shows
/// up: a background bake finishes at a different step on the client and the server (rule 9).
/// </summary>
public class WalkerPatrolTests
{
    /// <summary>Every destination change, as (step, walker, point), with the navmesh arriving at <paramref name="meshTick"/>.</summary>
    private static List<(long Tick, int Walker, Vector3 Point)> Patrol(int meshTick)
    {
        using var t = TestApp.Create(app => app.AddPlugin(new NavigationPlugin()));
        var mesh = t.Get<NavMesh3D>();
        t.App.AddSystem(Phase.FixedUpdate, new WalkerBrainSystem(mesh, new Random(SandboxPluginSeed)), SystemOrder.BeforePhysics - 200);
        var walkers = new Entity[4];
        for (var i = 0; i < walkers.Length; i++)
            walkers[i] = t.World.CreateEntity(new Transform3D(new Vector3(i, 0, 0)), new NavAgent { Speed = Walkers.PatrolSpeed }, new Walker { Wait = 1f + i * 0.4f });
        var data = NavMeshData.Bake(OpenFloor(), null, TestContext.Current.CancellationToken);
        var log = new List<(long, int, Vector3)>();
        var last = new Vector3?[walkers.Length];
        for (var step = 1; step <= 400; step++)
        {
            if (step == meshTick) mesh.SetData(data);
            t.StepFixed(1);
            for (var i = 0; i < walkers.Length; i++)
            {
                var agent = walkers[i].Get<NavAgent>();
                if (!agent.HasDestination || last[i] == agent.Destination) continue;
                last[i] = agent.Destination;
                log.Add((step, i, agent.Destination));
            }
        }
        return log;
    }

    private const int SandboxPluginSeed = SandboxPlugin.Seed + 1;

    [Fact]
    public void Patrols_start_on_a_fixed_step_whenever_the_navmesh_arrives()
    {
        var early = Patrol(meshTick: 1);
        var late = Patrol(meshTick: 300); // long after the first walkers' waits ran out
        Assert.NotEmpty(early);
        Assert.Equal(early, late);
        Assert.All(early, e => Assert.True(e.Tick > Walkers.PatrolStartTick, $"walker {e.Walker} picked a point on step {e.Tick}"));
    }
}

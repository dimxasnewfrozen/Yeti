using System.Numerics;
using Xunit;
using Yeti.Testing;
using Yeti.Transforms;

namespace Wildwood.Tests;

/// <summary>
/// Wildwood's rules, headless, on its real level (samples/Wildwood/assets): the whole hunt played by the autopilot (by
/// components, no coordinates), the trail's order, the creature startling, restarts, and the bow's maths.
/// </summary>
public class WildwoodTests
{
    internal static string Assets => Path.Combine(AppContext.BaseDirectory, "wildwood-assets");

    private static TestApp Level(bool autopilot)
    {
        var t = TestApp.Create(new TestAppOptions { AssetDirectory = Assets, HotReload = false }, app =>
            app.AddPlugin(new HuntPlugin(new HuntConfig { Autopilot = autopilot })));
        t.StepFixed(2);
        return t;
    }

    /// <summary>Steps until <paramref name="done"/> or <paramref name="seconds"/> of game time.</summary>
    private static void StepUntil(TestApp t, Func<bool> done, float seconds)
    {
        for (var i = 0; i < seconds * 60 && !done(); i++) t.StepFixed(1);
    }

    [Fact]
    public void TheLevelHasAHunterACreatureOnItsRouteAndAnOrderedTrail()
    {
        using var t = Level(autopilot: false);
        var hunt = t.Get<HuntState>();
        Assert.True(hunt.Hunter.IsAlive);
        Assert.True(hunt.Creature.IsAlive);
        Assert.True(hunt.Creature.Get<Creature>().Target.Has<RoutePoint>(), "the stag's instance names its first route point");
        var orders = t.All<Track>().Select(e => e.Get<Track>().Order).Order().ToArray();
        Assert.Equal(Enumerable.Range(1, orders.Length), orders);
        Assert.Equal(TrackKind.Clearing, t.All<Track>().MaxBy(e => e.Get<Track>().Order).Get<Track>().Kind);
        Assert.True(t.All<TrailPoint>().Count > 20);
        Assert.Equal(HuntPhase.Tracking, hunt.Phase);
    }

    [Fact]
    public void TheAutopilotFollowsTheTracksInOrderAndTakesTheStagToTheEnd()
    {
        using var t = Level(autopilot: true);
        var hunt = t.Get<HuntState>();
        StepUntil(t, () => hunt.Phase == HuntPhase.End, 240f);

        Assert.Equal(HuntPhase.End, hunt.Phase);
        Assert.All(t.All<Track>(), e => Assert.True(e.Get<Track>().Found));
        var found = hunt.Events.Where(e => e.Kind == HuntEventKind.TrackFound).Select(e => e.Entity.Get<Track>().Order).ToArray();
        Assert.Equal(found.Order(), found);
        Assert.Equal(0f, hunt.Creature.Get<Health>().Current);
        Assert.Equal(CreatureMood.Down, hunt.Creature.Get<Creature>().Mood);
        Assert.Contains(hunt.Events, e => e.Kind == HuntEventKind.Hit);
        Assert.Contains(hunt.Events, e => e.Kind == HuntEventKind.Fell);
        Assert.InRange(hunt.Hunter.Get<Hunter>().Shots, 1, 5);
        Assert.InRange(hunt.Elapsed, 45f, 200f);
    }

    [Fact]
    public void AHunterRunningNearTheStagStartlesItAndItBolts()
    {
        using var t = Level(autopilot: false);
        var hunt = t.Get<HuntState>();
        var stag = hunt.Creature;
        var hearing = stag.Get<Creature>().HearingDistance;
        // Put the hunter inside earshot (from the stag's own position) and run at it.
        var at = stag.WorldPosition() + new Vector3(hearing * 0.7f, 0, 0);
        hunt.Hunter.TeleportToWorld(at + new Vector3(0, 2f, 0));
        // Run at it until it notices: running is loud.
        for (var i = 0; i < 600 && !hunt.Events.Any(e => e.Kind == HuntEventKind.Startled); i++)
        {
            ref var input = ref hunt.Hunter.Get<HunterInput>();
            var to = stag.WorldPosition() - hunt.Hunter.WorldPosition();
            input.Move = Vector2.Normalize(new Vector2(to.X, to.Z));
            input.Walk = false;
            t.StepFixed(1);
        }
        Assert.Contains(hunt.Events, e => e.Kind == HuntEventKind.Startled);
        Assert.Equal(CreatureMood.Fleeing, stag.Get<Creature>().Mood);
    }

    [Fact]
    public void RestartingSpawnsTheLevelAgainWithTheTrailUnfound()
    {
        using var t = Level(autopilot: true);
        var hunt = t.Get<HuntState>();
        StepUntil(t, () => hunt.EventCount > 0, 60f);
        Assert.Contains(t.All<Track>(), e => e.Get<Track>().Found);
        var generation = hunt.Generation;

        hunt.RestartRequested = true;
        t.StepFixed(2);
        Assert.Equal(generation + 1, hunt.Generation);
        Assert.Equal(HuntPhase.Tracking, hunt.Phase);
        Assert.All(t.All<Track>(), e => Assert.False(e.Get<Track>().Found));
        Assert.Single(t.All<Hunter>());
        Assert.Single(t.All<Creature>());
    }

    [Fact]
    public void ALevelTheEditorPutBackStartsTheHuntOverAndRestartReplacesIt()
    {
        using var t = Level(autopilot: true);
        var hunt = t.Get<HuntState>();
        StepUntil(t, () => hunt.EventCount > 0, 60f);

        // What the editor's Stop does: every entity goes, the authored level comes back, and the app is told.
        foreach (var e in hunt.LevelRoots.ToArray()) e.DeleteTree();
        var scenes = t.Get<Yeti.Scenes.Scenes>();
        scenes.SpawnAll(hunt.Scene, t.World, new Yeti.Entity[scenes.Get(hunt.Scene).RootCount], default, Yeti.Scenes.SpawnOptions.Authored);
        t.App.NotifyWorldRestored();
        Assert.Equal((HuntPhase.Tracking, 0f, 0), (hunt.Phase, hunt.Elapsed, hunt.EventCount));
        t.StepFixed(2);
        Assert.True(hunt.Hunter.IsAlive);

        hunt.RestartRequested = true;
        t.StepFixed(2);
        Assert.Single(t.All<Hunter>());
        Assert.Single(t.All<Creature>());
    }

    [Theory]
    [InlineData(20f, 0f)]
    [InlineData(40f, -3f)]
    [InlineData(30f, 4f)]
    public void TheBallisticPitchLandsTheArrowOnItsTarget(float x, float y)
    {
        const float speed = 52f, gravity = 9.81f;
        var pitch = AutopilotSystem.BallisticPitch(x, y, speed, gravity);
        var vx = speed * MathF.Cos(pitch);
        var time = x / vx;
        var height = speed * MathF.Sin(pitch) * time - 0.5f * gravity * time * time;
        Assert.Equal(y, height, 2);
    }

    [Fact]
    public void SegmentDistanceFindsTheClosestApproach()
    {
        var (s, d) = ArrowSystem.SegmentDistance(new Vector3(-1, 1, 0), new Vector3(1, 1, 0), new Vector3(0, 0, -1), new Vector3(0, 0, 1));
        Assert.Equal(0.5f, s, 3);
        Assert.Equal(1f, d, 3);
    }
}

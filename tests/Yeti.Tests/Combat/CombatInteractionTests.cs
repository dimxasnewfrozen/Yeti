using System.Numerics;
using System.Text;
using Yeti.Animation;
using Yeti.Combat;
using Yeti.Interaction;
using Yeti.Scripting;
using Yeti.Testing;
using Yeti.Transforms;

namespace Yeti.Tests.Combat;

/// <summary>
/// M18 combat and interaction building blocks, headless: hitbox/hurtbox overlap (once per window per victim, masks,
/// teams, owners, windows opened between steps, scripts), the shape math, hit-stop, attack windows from animation
/// events and from <see cref="AnimationTiming"/> data, and the interaction finder (nearest, priority, facing, line of
/// sight). Overlap and finder steady states allocate nothing.
/// </summary>
public sealed class CombatInteractionTests
{
    private const double Dt = 1.0 / 60;

    private static App NewApp()
    {
        var app = new App(new AppConfig { FixedHz = 60 });
        app.AddPlugin(new CombatPlugin());
        app.AddPlugin(new InteractionPlugin());
        app.Startup();
        return app;
    }

    private static void Step(App app, int steps = 1)
    {
        var target = app.Time.FixedTick + steps;
        while (app.Time.FixedTick < target) app.Update(Dt);
    }

    private static Entity Fighter(App app, Vector3 at, int team = 0) =>
        app.World.CreateEntity(new Transform3D(at), new Hurtbox(CombatShape.Capsule(0.4f, 1.8f, new Vector3(0, 0.9f, 0))) { Team = team });

    private static Entity Sword(App app, Entity owner, Vector3 at, int team = 0) =>
        app.World.CreateEntity(new Transform3D(at), new Hitbox(CombatShape.Box(new Vector3(0.2f, 0.2f, 1.2f)), owner, "sword") { Team = team, Id = 7 });

    // ---------------------------------------------------------------- hitboxes

    [Fact]
    public void A_hit_fires_once_per_window_per_victim_however_long_the_overlap_lasts()
    {
        var app = NewApp();
        var hitboxes = app.Resources.Get<Hitboxes>();
        var attacker = Fighter(app, Vector3.Zero);
        var victim = Fighter(app, new Vector3(1f, 0, 0));
        var sword = Sword(app, attacker, new Vector3(1f, 1f, 0));
        var hits = new List<HitEvent>();

        Step(app);
        Assert.True(hitboxes.Events.IsEmpty); // inactive

        hitboxes.Activate(sword);
        for (var i = 0; i < 10; i++)
        {
            Step(app);
            hits.AddRange(hitboxes.Events.ToArray());
        }
        var hit = Assert.Single(hits);
        Assert.Equal(attacker, hit.Attacker);
        Assert.Equal(victim, hit.Victim);
        Assert.Equal(sword, hit.Hitbox);
        Assert.Equal(7, hit.HitboxId);
        Assert.Equal(1, hit.Window);
        Assert.InRange(hit.Point.X, 0.5f, 1.5f);
        Assert.Equal(1, hitboxes.VictimCount(sword));

        // Off and on again: a new window hits the victim again, once.
        hitboxes.Deactivate(sword);
        Step(app);
        sword.Get<Hitbox>().Active = true;
        hits.Clear();
        for (var i = 0; i < 5; i++)
        {
            Step(app);
            hits.AddRange(hitboxes.Events.ToArray());
        }
        Assert.Equal(2, Assert.Single(hits).Window);

        // Activate while active restarts the window (a combo's next swing).
        hits.Clear();
        hitboxes.Activate(sword);
        Step(app);
        hits.AddRange(hitboxes.Events.ToArray());
        Assert.Equal(3, Assert.Single(hits).Window);
    }

    [Fact]
    public void Several_hurtboxes_of_one_victim_count_once_and_several_victims_each_once()
    {
        var app = NewApp();
        var hitboxes = app.Resources.Get<Hitboxes>();
        var attacker = Fighter(app, new Vector3(-5, 0, 0));
        var victim = Fighter(app, new Vector3(0, 0, 0));
        // A head hurtbox on a child, owned by the victim.
        var head = app.World.CreateEntity(new Transform3D(new Vector3(0, 1.7f, 0)), new Hurtbox(CombatShape.Sphere(0.25f), victim) { Id = 2 });
        victim.AddChild(head);
        var other = Fighter(app, new Vector3(0, 0, 1.5f));
        var blast = app.World.CreateEntity(new Transform3D(new Vector3(0, 1f, 0.75f)), new Hitbox(CombatShape.Sphere(2f), attacker));
        hitboxes.Activate(blast);
        Step(app);
        var victims = hitboxes.Events.ToArray().Select(e => e.Victim).ToList();
        Assert.Equal(2, victims.Count);
        Assert.Contains(victim, victims);
        Assert.Contains(other, victims);
    }

    [Fact]
    public void Masks_teams_owners_and_disabled_hurtboxes_are_respected()
    {
        var app = NewApp();
        var hitboxes = app.Resources.Get<Hitboxes>();
        var attacker = Fighter(app, Vector3.Zero, team: 1);
        var ally = Fighter(app, new Vector3(1, 0, 0), team: 1);
        var enemy = Fighter(app, new Vector3(-1, 0, 0), team: 2);
        var masked = app.World.CreateEntity(new Transform3D(new Vector3(0, 0, 1)), new Hurtbox(CombatShape.Capsule(0.4f, 1.8f, new Vector3(0, 0.9f, 0))) { Layer = 4 });
        var invulnerable = app.World.CreateEntity(new Transform3D(new Vector3(0, 0, -1)), new Hurtbox(CombatShape.Capsule(0.4f, 1.8f, new Vector3(0, 0.9f, 0))) { Enabled = false });
        var blast = app.World.CreateEntity(new Transform3D(new Vector3(0, 1, 0)), new Hitbox(CombatShape.Sphere(2.5f), attacker) { Team = 1, Mask = ~4u });
        hitboxes.Activate(blast);
        Step(app);
        var victims = hitboxes.Events.ToArray().Select(e => e.Victim).ToList();
        Assert.Equal([enemy], victims); // not itself, not its ally, not the masked layer, not the disabled one
        Assert.DoesNotContain(masked, victims);
        Assert.DoesNotContain(invulnerable, victims);
        Assert.DoesNotContain(ally, victims);

        // The hurtbox's own mask: it refuses layer 1 hitboxes.
        enemy.Get<Hurtbox>().Mask = ~1u;
        hitboxes.Activate(blast);
        Step(app);
        Assert.True(hitboxes.Events.IsEmpty);

        // Friendly fire lets the same team hit.
        enemy.Get<Hurtbox>().Mask = uint.MaxValue;
        hitboxes.FriendlyFire = true;
        hitboxes.Activate(blast);
        Step(app);
        Assert.Contains(ally, hitboxes.Events.ToArray().Select(e => e.Victim));
    }

    [Fact]
    public void A_window_opened_and_closed_between_two_steps_still_tests_once()
    {
        var app = NewApp();
        var hitboxes = app.Resources.Get<Hitboxes>();
        var attacker = Fighter(app, Vector3.Zero);
        Fighter(app, new Vector3(1f, 0, 0));
        var sword = Sword(app, attacker, new Vector3(1f, 1f, 0));
        hitboxes.Activate(sword); // a client frame turned it on...
        hitboxes.Deactivate(sword); // ...and off again before a fixed step ran
        Step(app);
        Assert.Single(hitboxes.Events.ToArray());
        Step(app);
        Assert.True(hitboxes.Events.IsEmpty);
    }

    [Fact]
    public void Animation_event_names_toggle_the_owners_named_hitbox()
    {
        var app = NewApp();
        var hitboxes = app.Resources.Get<Hitboxes>();
        var attacker = Fighter(app, Vector3.Zero);
        var sword = Sword(app, attacker, new Vector3(1f, 1f, 0));
        var stranger = Fighter(app, new Vector3(9, 0, 0));
        var strangerSword = Sword(app, stranger, new Vector3(9, 1, 0));

        Assert.True(hitboxes.HandleAnimationEvent(attacker, "hitbox_on:sword"));
        Assert.True(sword.Get<Hitbox>().Active);
        Assert.False(strangerSword.Get<Hitbox>().Active);
        Assert.False(hitboxes.HandleAnimationEvent(attacker, "footstep"));
        Assert.False(hitboxes.HandleAnimationEvent(attacker, "hitbox_on:axe")); // no such hitbox
        Assert.True(hitboxes.HandleAnimationEvent(attacker, "hitbox_off:sword"));
        Assert.False(sword.Get<Hitbox>().Active);

        hitboxes.OnPrefix = "on/";
        Assert.True(hitboxes.HandleAnimationEvent(attacker, "on/sword"));
        Assert.True(sword.Get<Hitbox>().Active);
    }

    [Fact]
    public void A_server_runs_the_same_windows_from_timing_data_without_animating()
    {
        // The clip's events as a client would load them (sidecar), read headless.
        var timing = new AnimationTiming();
        var punch = timing.AddClip("Punch", 0.81f);
        timing.AddEvent("Punch", "hitbox_on:fist", 0.255f);
        timing.AddEvent("Punch", "hitbox_off:fist", 0.5f, normalized: true);
        Assert.True(timing.TryGetWindow(punch, "hitbox_on:fist", "hitbox_off:fist", out var start, out var end));
        Assert.Equal(0.255f, start);
        Assert.Equal(0.405f, end, 5);

        var app = NewApp();
        var hitboxes = app.Resources.Get<Hitboxes>();
        var attacker = Fighter(app, Vector3.Zero);
        var fist = app.World.CreateEntity(new Transform3D(new Vector3(0.8f, 1.2f, 0)), new Hitbox(CombatShape.Sphere(0.2f), attacker, "fist"));
        Fighter(app, new Vector3(1f, 0, 0));

        var playhead = new ClipPlayhead(punch);
        var crossed = new List<int>();
        var activeTicks = new List<int>();
        var hitTick = -1;
        for (var tick = 0; tick < 60; tick++)
        {
            crossed.Clear();
            playhead.Advance(timing, (float)Dt, crossed);
            foreach (var e in crossed) hitboxes.HandleAnimationEvent(attacker, timing.EventName(punch, e));
            if (fist.Get<Hitbox>().Active) activeTicks.Add(tick);
            Step(app);
            if (hitboxes.Events.Length > 0) hitTick = tick;
        }
        // On from the tick whose span [t, t + dt) holds 0.255 s (tick 15) until the one holding 0.405 s (tick 24).
        Assert.Equal(15, activeTicks[0]);
        Assert.Equal(23, activeTicks[^1]);
        Assert.Equal(15, hitTick);
        Assert.True(playhead.Finished);
    }

    [Fact]
    public void Scripts_on_the_attacker_and_victim_receive_hits()
    {
        var app = new App(new AppConfig { FixedHz = 60 });
        app.AddPlugin(new CombatPlugin());
        app.Startup();
        var scripts = app.Resources.Get<ScriptRunner>();
        var attacker = Fighter(app, Vector3.Zero);
        var victim = Fighter(app, new Vector3(1, 0, 0));
        var a = scripts.Add<HitCounter>(attacker);
        var v = scripts.Add<HitCounter>(victim);
        var sword = Sword(app, attacker, new Vector3(1f, 1f, 0));
        app.Resources.Get<Hitboxes>().Activate(sword);
        Step(app, 3);
        Assert.Equal(1, a.Hits);
        Assert.Equal(1, v.Hits);
    }

    private sealed class HitCounter : Script, IScriptHandler<HitEvent>
    {
        public int Hits;

        public void OnEvent(in HitEvent e) => Hits++;
    }

    [Fact]
    public void The_overlap_step_allocates_nothing_once_warm()
    {
        var app = NewApp();
        var hitboxes = app.Resources.Get<Hitboxes>();
        for (var i = 0; i < 20; i++)
        {
            var f = Fighter(app, new Vector3(i * 0.7f, 0, 0), team: i % 3);
            var s = Sword(app, f, new Vector3(i * 0.7f + 0.5f, 1f, 0), team: i % 3);
            hitboxes.Activate(s);
        }
        Step(app, 3);
        Assert.Equal(0, Allocations.Fewest(() =>
        {
            for (var i = 0; i < 50; i++) hitboxes.Step();
        }));
    }

    // ---------------------------------------------------------------- shapes

    [Fact]
    public void Shape_overlaps_are_exact_for_touching_and_separated_shapes()
    {
        var identity = Matrix4x4.Identity;
        var sphere = CombatShape.Sphere(1f).ToWorld(identity);
        Assert.True(CombatOverlap.Test(sphere, CombatShape.Sphere(1f, new Vector3(1.99f, 0, 0)).ToWorld(identity), out _));
        Assert.False(CombatOverlap.Test(sphere, CombatShape.Sphere(1f, new Vector3(2.01f, 0, 0)).ToWorld(identity), out _));
        // A capsule 3 long in total, lying along X (rotated from Y), reaches 1.5 along X.
        var capsule = CombatShape.Capsule(0.5f, 3f, Vector3.Zero, Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2)).ToWorld(identity);
        Assert.True(CombatOverlap.Test(capsule, CombatShape.Sphere(0.5f, new Vector3(1.9f, 0, 0)).ToWorld(identity), out _));
        Assert.False(CombatOverlap.Test(capsule, CombatShape.Sphere(0.5f, new Vector3(2.1f, 0, 0)).ToWorld(identity), out _));
        Assert.False(CombatOverlap.Test(capsule, CombatShape.Sphere(0.5f, new Vector3(0, 1.1f, 0)).ToWorld(identity), out _));
        // Boxes: a 45° turned box's corner reaches sqrt(2)/2.
        var box = CombatShape.Box(Vector3.One).ToWorld(identity);
        var turned = CombatShape.Box(Vector3.One, new Vector3(1.2f, 0, 0), Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 4)).ToWorld(identity);
        Assert.True(CombatOverlap.Test(box, turned, out _)); // 0.5 + 0.707 > 1.2
        var far = CombatShape.Box(Vector3.One, new Vector3(1.25f, 0, 0), Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 4)).ToWorld(identity);
        Assert.False(CombatOverlap.Test(box, far, out _));
        // Box against capsule: an upright capsule of radius 0.15 beside the box's +X face (at 0.5), 0.1 away, touches.
        var beside = CombatShape.Capsule(0.15f, 2f, new Vector3(0.6f, 0, 0)).ToWorld(identity);
        Assert.True(CombatOverlap.Test(box, beside, out var p));
        Assert.Equal(0.5f, p.X, 3);
        Assert.False(CombatOverlap.Test(box, CombatShape.Capsule(0.15f, 2f, new Vector3(0.7f, 0, 0.7f)).ToWorld(identity), out _)); // 0.28 from the edge
        Assert.False(CombatOverlap.Test(box, CombatShape.Capsule(0.15f, 2f, new Vector3(0.7f, 0, 0)).ToWorld(identity), out _));
        // Entity scale scales the shape.
        Assert.True(CombatOverlap.Test(sphere, CombatShape.Sphere(1f, new Vector3(1.5f, 0, 0)).ToWorld(Matrix4x4.CreateScale(1.5f)), out _));
    }

    // ---------------------------------------------------------------- hit-stop

    [Fact]
    public void Hit_stop_freezes_time_for_real_seconds_then_restores_the_scale()
    {
        var app = NewApp();
        var stop = app.Resources.Get<HitStop>();
        app.Time.Scale = 0.5;
        stop.Trigger(0.1f);
        Assert.Equal(0, app.Time.Scale);
        var ticks = app.Time.FixedTick;
        for (var i = 0; i < 5; i++) app.Update(1.0 / 60); // 0.083 s
        Assert.Equal(ticks, app.Time.FixedTick); // frozen
        stop.Trigger(0.05f, 0.25f); // a second stop extends to the later end and keeps the lower scale
        Assert.Equal(0, app.Time.Scale);
        app.Update(1.0 / 60);
        Assert.True(stop.Active);
        for (var i = 0; i < 3; i++) app.Update(1.0 / 60);
        Assert.False(stop.Active);
        Assert.Equal(0.5, app.Time.Scale);
    }

    // ---------------------------------------------------------------- interaction

    private static Entity Usable(App app, Vector3 at, float radius = 2f, int priority = 0) =>
        app.World.CreateEntity(new Transform3D(at), new Interactable("prompt.use", radius, priority));

    [Fact]
    public void The_finder_picks_the_nearest_in_reach_then_by_priority()
    {
        var app = NewApp();
        var finder = app.Resources.Get<InteractionFinder>();
        var player = app.World.CreateEntity(new Transform3D(Vector3.Zero));
        var near = Usable(app, new Vector3(1, 0, 0));
        var far = Usable(app, new Vector3(0, 0, 1.5f));
        Usable(app, new Vector3(5, 0, 0)); // out of its radius
        Assert.True(finder.TryFind(player, out var target));
        Assert.Equal(near, target);

        far.Get<Interactable>().Priority = 1;
        Assert.True(finder.TryFind(player, out target));
        Assert.Equal(far, target);

        far.Get<Interactable>().Enabled = false;
        Assert.True(finder.TryFind(player, out target, out var interactable));
        Assert.Equal(near, target);
        Assert.Equal("prompt.use", interactable.Prompt);

        finder.MaxDistance = 0.5f;
        Assert.False(finder.TryFind(player, out _));
    }

    [Fact]
    public void Facing_limits_and_weights_the_choice()
    {
        var app = NewApp();
        var finder = app.Resources.Get<InteractionFinder>();
        // Facing +X (turned from +Z by +90° about Y).
        var player = app.World.CreateEntity(new Transform3D(Vector3.Zero, Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2)));
        var behind = Usable(app, new Vector3(-0.5f, 0, 0));
        var ahead = Usable(app, new Vector3(1.5f, 0, 0));
        Assert.True(finder.TryFind(player, out var target));
        Assert.Equal(behind, target); // 180°: the nearest

        finder.FacingAngle = 60f;
        Assert.True(finder.TryFind(player, out target));
        Assert.Equal(ahead, target);

        // Two in front: the one nearer to straight ahead wins once angle costs something.
        finder.FacingAngle = 180f;
        var aside = Usable(app, new Vector3(0, 0, 1.2f)); // 90° off, nearer than "ahead"
        Assert.True(finder.TryFind(player, out target));
        Assert.Equal(behind, target);
        behind.Get<Interactable>().Enabled = false;
        Assert.True(finder.TryFind(player, out target));
        Assert.Equal(aside, target);
        finder.AngleWeight = 1f;
        Assert.True(finder.TryFind(player, out target));
        Assert.Equal(ahead, target);
    }

    [Fact]
    public void Line_of_sight_skips_blocked_candidates_and_interact_raises_events()
    {
        var app = NewApp();
        var finder = app.Resources.Get<InteractionFinder>();
        var player = app.World.CreateEntity(new Transform3D(Vector3.Zero));
        var blocked = Usable(app, new Vector3(1, 0, 0), radius: 3f);
        var open = Usable(app, new Vector3(0, 0, 1.8f), radius: 3f);
        finder.EyeOffset = new Vector3(0, 1.6f, 0);
        finder.RequireLineOfSight = true;
        finder.LineOfSight = (from, to, target) => target != blocked; // a wall in front of "blocked"
        Assert.True(finder.TryFind(player, out var target));
        Assert.Equal(open, target);

        Step(app);
        Assert.True(finder.Interact(player));
        var e = Assert.Single(finder.Events.ToArray());
        Assert.Equal(player, e.Interactor);
        Assert.Equal(open, e.Target);
        Step(app);
        Assert.True(finder.Events.IsEmpty); // cleared each fixed step

        finder.LineOfSight = (_, _, _) => false;
        Assert.False(finder.Interact(player));
    }

    [Fact]
    public void The_finder_allocates_nothing_once_warm()
    {
        var app = NewApp();
        var finder = app.Resources.Get<InteractionFinder>();
        var player = app.World.CreateEntity(new Transform3D(Vector3.Zero));
        for (var i = 0; i < 30; i++) Usable(app, new Vector3(i * 0.1f, 0, 1), priority: i % 3);
        finder.RequireLineOfSight = true;
        LineOfSightTest test = (_, _, _) => true;
        finder.LineOfSight = test;
        finder.TryFind(player, out _);
        Assert.Equal(0, Allocations.Fewest(() =>
        {
            for (var i = 0; i < 100; i++) finder.TryFind(player, out _);
        }));
    }

    // ---------------------------------------------------------------- timing data

    [Fact]
    public void Animation_timing_reads_clip_lengths_and_events_from_gltf_and_the_sidecar()
    {
        const string gltf = """
            { "asset": { "version": "2.0" },
              "accessors": [ { "count": 2, "type": "SCALAR", "componentType": 5126, "max": [1.0] }, { "count": 2, "type": "SCALAR", "componentType": 5126, "max": [0.5] } ],
              "animations": [
                { "name": "Attack", "samplers": [ { "input": 0, "output": 1 }, { "input": 1, "output": 1 } ], "channels": [],
                  "extras": { "events": [ { "name": "whoosh", "time": 0.1 } ] } },
                { "name": "AVeryLongAnimationNameThatGoesOnAndOn", "samplers": [ { "input": 1, "output": 1 } ], "channels": [] } ] }
            """;
        const string table = """
            { "type": "yeti.animation-events", "version": 1, "data": { "Events": [
              { "Clip": "Attack", "Name": "hitbox_on:fist", "Time": 0.25, "Normalized": true },
              { "Clip": "Attack", "Name": "hitbox_off:fist", "Time": 0.6 } ] } }
            """;
        var timing = AnimationTiming.Read(Encoding.UTF8.GetBytes(gltf), Encoding.UTF8.GetBytes(table));
        Assert.Equal(2, timing.ClipCount);
        Assert.Equal(1f, timing.Duration(0));
        Assert.Equal("AVeryLongAnimationNameThatGoesOnAndOn", timing.ClipName(1)); // whole, like the client's names (M24)
        Assert.Equal(1, timing.FindClip("AVeryLongAnimationNameThatGoesO")); // a name cut to 31 as before M24 still finds it
        Assert.Equal(-1, timing.FindClip("AVeryLong")); // only the old cut length counts as a cut name
        Assert.Equal(0.5f, timing.Duration(1));
        Assert.Equal([0.1f, 0.25f, 0.6f], timing.EventTimes(0).ToArray());
        Assert.Equal("whoosh", timing.EventName(0, 0));
        Assert.Equal(0.25f, timing.FindEvent(0, "hitbox_on:fist"));
        Assert.True(timing.TryGetWindow(0, "hitbox_on:fist", "hitbox_off:fist", out var on, out var off));
        Assert.Equal((0.25f, 0.6f), (on, off));

        // Looping playheads wrap like the client's animator, crossing each event once per pass.
        var playhead = new ClipPlayhead(0, loop: true);
        var crossed = new List<int>();
        for (var i = 0; i < 150; i++) playhead.Advance(timing, 1f / 60, crossed);
        Assert.Equal(3, crossed.Count(c => c == 1)); // 2.5 passes: 0.25 crossed three times
    }
}

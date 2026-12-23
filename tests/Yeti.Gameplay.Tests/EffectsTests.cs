using System.Numerics;
using Xunit;
using Yeti.Atmosphere;
using Yeti.Backend;
using Yeti.Client;
using Yeti.Graphics;
using Yeti.Input;
using Yeti.Surfaces;
using Yeti.Transforms;
using Yeti.UI;

namespace Yeti.Gameplay.Tests;

public class EffectsTests
{
    private static World3D WithClient() => new(also: static app =>
    {
        app.AddPlugin(new ClientPlugin(new WindowConfig { Width = 640, Height = 360, Backend = new NullBackend() }));
        app.AddPlugin(new GameplayClientPlugin());
    });

    [Fact]
    public void A_day_clock_moves_the_hour_over_midnight_and_says_so()
    {
        using var w = new World3D();
        var clock = w.World.CreateEntity(new TimeOfDay(22.9f), new DayClock { DayLength = 0.4f }); // an hour a second
        var hours = w.Run<HourPassed>(3).Select(static e => e.Hour);
        Assert.Equal([23, 0, 1], hours);
        Assert.Equal(1.9f, clock.Get<TimeOfDay>().Hours, 0.05f);
        clock.Get<DayClock>().Enabled = false;
        var at = clock.Get<TimeOfDay>().Hours;
        w.Run(1);
        Assert.Equal(at, clock.Get<TimeOfDay>().Hours);
    }

    [Fact]
    public void A_light_flickers_below_what_is_set_and_follows_a_new_setting()
    {
        using var w = WithClient();
        var light = w.World.CreateEntity(new Transform3D(), new PointLight(Color.White, 2f), new LightFlicker { Amount = 0.5f });
        var (least, most) = (float.MaxValue, 0f);
        void Watch()
        {
            (least, most) = (float.MaxValue, 0f);
            for (var i = 0; i < 120; i++)
            {
                w.App.Step();
                (least, most) = (MathF.Min(least, light.Get<PointLight>().Intensity), MathF.Max(most, light.Get<PointLight>().Intensity));
            }
        }
        Watch();
        Assert.InRange(least, 1f, 1.4f);
        Assert.InRange(most, 1.6f, 2f);
        light.Get<PointLight>().Intensity = 4f;
        Watch();
        Assert.InRange(most, 3.2f, 4f);
        light.Get<LightFlicker>().Enabled = false;
        w.App.Step();
        Assert.Equal(4f, light.Get<PointLight>().Intensity);
    }

    [Fact]
    public void Steps_ask_what_the_ground_is_made_of_and_come_faster_at_a_run()
    {
        using var w = WithClient();
        var grass = w.Box(new Vector3(0, 0.05f, 0), new Vector3(20, 0.1f, 200)); // over the floor
        grass.Add(new ColliderSurface(new SurfaceMaterial(7)));
        var player = w.Player(new Vector3(0, 0.1f, 0));
        player.Add(new Footsteps());
        var space = w.App.Get<GameplaySpace>();
        var under = space.Surface3D!;
        var steps = new List<ushort>();
        space.Surface3D = at =>
        {
            steps.Add(under(at).Id);
            return under(at);
        };
        w.Run(0.5);
        steps.Clear();
        w.App.Input.Press(Key.W);
        w.Run(3); // 2 m/s, 0.8 m apart
        var walking = steps.Count;
        Assert.InRange(walking, 6, 9);
        Assert.All(steps, static s => Assert.Equal(7, s)); // not the player's own body, nor the floor below
        w.App.Input.Press(Key.LeftShift);
        w.Run(3);
        Assert.True(steps.Count - walking > walking, $"{walking}, then {steps.Count - walking}");
    }

    [Fact]
    public void A_hit_flashes_and_shows_a_number_and_the_look_comes_back()
    {
        using var w = WithClient();
        var victim = w.Person(new Vector3(0, 0, 3), team: 2);
        victim.Add(new Health(50f));
        victim.Add(new CombatEffects());
        victim.Add(new HealthBar());
        var red = new Material { Albedo = Color.Red };
        var body = w.World.CreateEntity(new Transform3D(), new MeshRenderer(default, red));
        victim.AddChild(body);
        w.Run(0.1);
        w.App.Get<Damage>().Deal(victim, 20f);
        w.App.Step();
        w.App.Step();
        Assert.Equal(Color.White, body.Get<MeshRenderer>().Material.Albedo);
        Assert.Equal(1, w.App.Get<FloatingText>().ActiveCount);
        w.Run(0.5);
        Assert.Equal(Color.Red, body.Get<MeshRenderer>().Material.Albedo);
    }

    [Fact]
    public void Particles_move_in_a_paused_scene_for_an_editor_and_a_finished_burst_stays()
    {
        using var w = WithClient();
        var particles = w.App.Get<Particles>();
        var fire = w.World.CreateEntity(new Transform3D(), new ParticleEmitter { Rate = 100 });
        var burst = w.World.CreateEntity(new Transform3D(), new ParticleEmitter { Rate = 0, Loop = false, Duration = 0.1f, DestroyWhenDone = true });
        w.App.App.Time.Paused = true;
        for (var i = 0; i < 30; i++) w.App.Step();
        Assert.Equal(0, particles.Count(fire));
        particles.MovesWhilePaused = true;
        for (var i = 0; i < 60; i++) w.App.Step();
        Assert.True(particles.Count(fire) > 5);
        Assert.True(burst.IsAlive);
        w.App.App.Time.Paused = false;
        for (var i = 0; i < 60; i++) w.App.Step();
        Assert.False(burst.IsAlive);
    }

    [Fact]
    public void An_attack_timed_by_its_animation_hits_with_its_own_shape_when_the_clip_says_so()
    {
        using var w = new World3D();
        var attacker = w.Person(Vector3.Zero, team: 1);
        attacker.Add(new MeleeAttack { Timing = AttackTiming.AnimationEvents, Duration = 0.8f });
        var victim = w.Person(new Vector3(0, 0, 1.2f), team: 2);
        victim.Add(new Health(50f));
        w.Run(0.1);
        attacker.Get<CharacterInput>().Attack = true;
        Assert.Empty(w.Run<Damaged>(0.3)); // the arm is still going back
        w.App.Get<Yeti.Combat.Hitboxes>().HandleAnimationEvent(attacker, "hitbox_on:melee");
        Assert.Equal(20f, Assert.Single(w.Run<Damaged>(0.3)).Amount);
    }
}

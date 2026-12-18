using System.Numerics;
using Yeti.Graphics;
using Yeti.Testing;
using Yeti.Transforms;

namespace Yeti.Client.Tests;

/// <summary>M18 phase B: camera rigs (springs, look-ahead, dead zone, collision), occluder selection and shake, headless.</summary>
public class CameraFxTests
{
    private const float Dt = 1f / 60f;

    // ---------------------------------------------------------------- rig maths

    [Fact]
    public void Damp_is_critically_damped_frame_rate_independent_and_never_overshoots()
    {
        float Run(float dt, float seconds, float smooth)
        {
            float x = 0, v = 0;
            for (var t = 0f; t < seconds - 1e-5f; t += dt)
            {
                x = CameraRigMath.Damp(x, 10f, ref v, smooth, dt);
                Assert.InRange(x, 0f, 10f); // no overshoot
            }
            return x;
        }

        // About 87% of the way after two smooth times, at any frame rate.
        var at60 = Run(1f / 60f, 0.4f, 0.2f);
        var at30 = Run(1f / 30f, 0.4f, 0.2f);
        Assert.InRange(at60, 7.5f, 9.5f);
        Assert.Equal(at60, at30, 0.25f);
        Assert.Equal(10f, Run(1f / 60f, 3f, 0.2f), 0.01f); // settles
        float snapVelocity = 5;
        Assert.Equal(10f, CameraRigMath.Damp(0f, 10f, ref snapVelocity, 0f, Dt)); // 0 smooth time snaps
        Assert.Equal(0f, snapVelocity);
        float velocity = 0;
        Assert.Equal(370f, CameraRigMath.DampAngle(350f, 10f, ref velocity, 0f, Dt), 2); // the short way: 350 → 370, not down to 10
        Assert.Equal(20f, CameraRigMath.DeltaAngle(350f, 10f), 3);
        Assert.Equal(-20f, CameraRigMath.DeltaAngle(10f, 350f), 3);
    }

    [Fact]
    public void Look_ahead_leads_by_horizontal_velocity_and_is_capped()
    {
        Assert.Equal(new Vector3(2, 0, 1), CameraRigMath.LookAhead(new Vector3(4, 9, 2), 0.5f, 10f)); // vertical ignored
        var capped = CameraRigMath.LookAhead(new Vector3(100, 0, 0), 1f, 3f);
        Assert.Equal(3f, capped.Length(), 3);
        Assert.Equal(Vector3.Zero, CameraRigMath.LookAhead(new Vector3(5, 0, 0), 0f, 3f));
    }

    [Fact]
    public void The_dead_zone_ignores_small_moves_and_drags_at_its_edge()
    {
        var half = new Vector3(1f, 0.5f, 1f);
        var goal = Vector3.Zero;
        Assert.Equal(goal, CameraRigMath.DeadZone(goal, new Vector3(0.8f, 0.3f, -0.9f), half)); // inside: no move
        Assert.Equal(new Vector3(2f, 0f, 0f), CameraRigMath.DeadZone(goal, new Vector3(3f, 0f, 0f), half)); // dragged to the edge
        Assert.Equal(new Vector3(0f, -1.5f, 0f), CameraRigMath.DeadZone(goal, new Vector3(0f, -2f, 0f), half));
        Assert.Equal(new Vector3(3f, 2f, 1f), CameraRigMath.DeadZone(goal, new Vector3(3f, 2f, 1f), Vector3.Zero)); // no zone: exact
    }

    [Fact]
    public void Collision_pulls_in_at_once_and_eases_back_out()
    {
        var blocked = true;
        var casts = 0;
        CameraCast cast = (Vector3 origin, Vector3 direction, float distance, float radius, uint mask, out float hit) =>
        {
            casts++;
            Assert.Equal(0.25f, radius);
            Assert.Equal(1f, direction.Length(), 3);
            hit = 2f;
            return blocked;
        };
        var rig = new CameraRig { Distance = 6f, Pitch = 0f };
        var state = default(CameraRigState);
        var target = new Vector3(0, 0, 0);
        CameraRigSystem.Step(rig, ref state, target, Dt, cast);
        Assert.Equal(2f, state.CollisionDistance, 3); // in at once
        Assert.True(state.Blocked);
        CameraRigSystem.Step(rig, ref state, target, Dt, cast);
        Assert.Equal(2f, state.CollisionDistance, 3);

        blocked = false;
        CameraRigSystem.Step(rig, ref state, target, Dt, cast);
        Assert.InRange(state.CollisionDistance, 2.0001f, 5.9f); // easing out, not jumping
        for (var i = 0; i < 120; i++) CameraRigSystem.Step(rig, ref state, target, Dt, cast);
        Assert.Equal(6f, state.CollisionDistance, 2);
        Assert.False(state.Blocked);
        Assert.Equal(123, casts);

        // Never closer than MinDistance; no cast hook: no collision.
        blocked = true;
        CameraRigSystem.Step(rig with { MinDistance = 3f }, ref state, target, Dt, cast);
        Assert.Equal(3f, state.CollisionDistance, 3);
        var free = default(CameraRigState);
        CameraRigSystem.Step(rig, ref free, target, Dt, null);
        Assert.Equal(6f, free.CollisionDistance, 3);
    }

    [Fact]
    public void The_rig_places_the_camera_on_its_orbit_and_follows_with_look_ahead()
    {
        var app = new App(new AppConfig { FixedHz = 60 });
        var rigs = new CameraRigs();
        app.AddSystem(Phase.PostUpdate, new CameraRigSystem(rigs, null), SystemOrder.Engine + 50);
        app.Startup();
        var hero = app.World.CreateEntity(new Transform3D(new Vector3(10, 0, 0)));
        var camera = app.World.CreateEntity(new Transform3D(), new Camera3D(), new CameraRig
        {
            Target = hero, TargetOffset = new Vector3(0, 2, 0), Distance = 5f, Pitch = 0f, Yaw = 90f, Collision = false,
        });
        app.Update(Dt);
        app.Update(Dt); // the state is added on the first frame, the rig snaps on the next
        var t = camera.Get<Transform3D>();
        // Yaw 90: the camera sits on the focus's +X side, looking down −X at it.
        Near(new Vector3(15, 2, 0), t.Position);
        Assert.Equal(-1f, Vector3.Transform(-Vector3.UnitZ, t.Rotation).X, 3);
        Near(new Vector3(15, 2, 0), camera.Get<RenderMatrix>().Value.Translation); // drawn from there this frame

        // Running along +Z at 6 m/s with 0.5 s of look-ahead: the focus settles 3 m ahead.
        camera.Get<CameraRig>().LookAhead = 0.5f;
        camera.Get<CameraRig>().PositionSmoothing = 0f; // no follow lag, so only the look-ahead offsets the focus
        camera.Get<CameraRig>().MaxLookAhead = 10f;
        for (var i = 0; i < 240; i++)
        {
            hero.Get<Transform3D>().Position += new Vector3(0, 0, 6f * Dt);
            app.Update(Dt);
        }
        var s = camera.Get<CameraRigState>();
        var heroAt = hero.Get<Transform3D>().Position + new Vector3(0, 2, 0);
        Assert.Equal(3f, s.Focus.Z - heroAt.Z, 0.15f);
        Assert.Equal(heroAt.X, s.Focus.X, 2);
    }

    private static void Near(Vector3 expected, Vector3 actual, float tolerance = 1e-3f) =>
        Assert.True(Vector3.Distance(expected, actual) <= tolerance, $"expected {expected}, got {actual}");

    /// <summary>Reads the camera's render matrix at the end of PostUpdate, where world-space UI lays out.</summary>
    private sealed class LateProbe(Entity camera) : GameSystem
    {
        public Vector3 Seen;

        protected override void OnUpdate() => Seen = camera.Get<RenderMatrix>().Value.Translation;
    }

    [Fact]
    public void The_render_matrix_is_final_before_late_post_update_readers_like_world_space_ui()
    {
        var app = new App(new AppConfig { FixedHz = 60 });
        app.AddSystem(Phase.PostUpdate, new CameraRigSystem(new CameraRigs(), null), SystemOrder.Engine + 50);
        app.AddSystem(Phase.PostUpdate, new CameraShakeSystem(), SystemOrder.Engine + 60);
        app.Startup();
        var hero = app.World.CreateEntity(new Transform3D());
        var camera = app.World.CreateEntity(new Transform3D(), new Camera3D(),
            new CameraRig { Target = hero, Distance = 4f, Pitch = 0f, PositionSmoothing = 0f, RotationSmoothing = 0f, Collision = false },
            new CameraShake { Seed = 3 });
        var probe = new LateProbe(camera);
        app.AddSystem(Phase.PostUpdate, probe, SystemOrder.Final);
        app.Update(Dt);
        app.Update(Dt);
        camera.Get<CameraShake>().AddTrauma(1f);
        for (var i = 0; i < 10; i++)
        {
            hero.Get<Transform3D>().Position = new Vector3(i, 0, 0); // moved this frame, before propagation
            app.Update(Dt);
            // What a Final reader sees is this frame's rig and shake, not last frame's.
            Assert.Equal(camera.Get<RenderMatrix>().Value.Translation, probe.Seen);
            Assert.Equal(i, camera.Get<CameraRigState>().Focus.X, 3);
            Assert.True(Vector3.Distance(probe.Seen, new Vector3(i, 1.6f, 4f)) < 0.5f); // shaken around this frame's spot
        }
    }

    // ---------------------------------------------------------------- occluders

    private static (App App, CameraOccluders Occluders) OccluderApp()
    {
        var app = new App(new AppConfig { FixedHz = 60 });
        var occluders = new CameraOccluders();
        app.AddSystem(Phase.PostUpdate, new CameraOccluderSystem(occluders, null, null), SystemOrder.Engine + 70);
        app.Startup();
        return (app, occluders);
    }

    private static Entity Wall(App app, Vector3 at, Vector3 size, int group = 0, bool fade = true) =>
        app.World.CreateEntity(new Transform3D(at, Quaternion.Identity, size),
            new CameraOccluder { BoundsSize = Vector3.One, FadeTime = 0f, Group = group, FadeWhenBlocking = fade });

    [Fact]
    public void Occluders_between_the_camera_and_its_target_fade_and_others_dont()
    {
        var (app, occluders) = OccluderApp();
        var between = Wall(app, new Vector3(0, 1, 5), new Vector3(4, 3, 0.2f));
        var aside = Wall(app, new Vector3(8, 1, 5), new Vector3(4, 3, 0.2f));
        var behind = Wall(app, new Vector3(0, 1, -3), new Vector3(4, 3, 0.2f)); // past the target
        var grazing = Wall(app, new Vector3(2.15f, 1, 5), new Vector3(4, 3, 0.2f)); // its edge 0.15 m from the line: within the 0.3 m thickness
        app.Update(Dt); // propagation
        occluders.Focus(new Vector3(0, 2, 10), new Vector3(0, 1, 0));
        app.Update(Dt);

        Assert.Equal(0.7f, between.Get<CameraOccluder>().Fade, 3); // keeps 30% of its pixels
        Assert.Equal(0f, aside.Get<CameraOccluder>().Fade);
        Assert.Equal(0f, behind.Get<CameraOccluder>().Fade);
        Assert.Equal(0.7f, grazing.Get<CameraOccluder>().Fade, 3);
        Assert.Equal(2, occluders.FadedCount);
        Assert.Equal((byte)MathF.Round(0.7f * 255f), occluders.FadeOf(between.Id, out var shadows));
        Assert.True(shadows);
        Assert.Equal(0, occluders.FadeOf(aside.Id, out _));

        // No focus next frame: everything comes back.
        app.Update(Dt);
        Assert.Equal(0f, between.Get<CameraOccluder>().Fade);
        Assert.Equal(0, occluders.FadedCount);
    }

    [Fact]
    public void A_volume_holding_the_target_cuts_its_group_away_and_fades_take_time()
    {
        var (app, occluders) = OccluderApp();
        var hero = app.World.CreateEntity(new Transform3D(new Vector3(0, 0, 0)));
        var roof = Wall(app, new Vector3(0, 3, 0), new Vector3(6, 0.2f, 6), group: 2, fade: false);
        roof.Get<CameraOccluder>().FadeTime = 0.5f;
        roof.Get<CameraOccluder>().CastShadowsWhenHidden = false;
        var house = app.World.CreateEntity(new Transform3D(new Vector3(0, 1.5f, 0), Quaternion.Identity, new Vector3(6, 3, 6)), new OccluderVolume(2));
        app.Update(Dt);
        for (var i = 0; i < 15; i++) // a quarter of a second
        {
            occluders.Focus(new Vector3(0, 12, 8), new Vector3(0, 1, 0), hero);
            app.Update(Dt);
        }
        Assert.True(occluders.IsGroupHidden(2));
        Assert.Equal(0.5f, roof.Get<CameraOccluder>().Fade, 0.05f); // halfway through its 0.5 s fade
        for (var i = 0; i < 30; i++)
        {
            occluders.Focus(new Vector3(0, 12, 8), new Vector3(0, 1, 0), hero);
            app.Update(Dt);
        }
        Assert.Equal(1f, roof.Get<CameraOccluder>().Fade);
        Assert.Equal(255, occluders.FadeOf(roof.Id, out var shadows));
        Assert.False(shadows); // CastShadowsWhenHidden off

        // The hero walks out: the roof comes back. A game trigger can hide the group by hand.
        hero.Get<Transform3D>().Position = new Vector3(20, 0, 0);
        for (var i = 0; i < 40; i++)
        {
            occluders.Focus(new Vector3(20, 12, 8), new Vector3(20, 1, 0), hero);
            app.Update(Dt);
        }
        Assert.Equal(0f, roof.Get<CameraOccluder>().Fade);
        occluders.SetGroupHidden(2, true);
        roof.Get<CameraOccluder>().FadeTime = 0f;
        app.Update(Dt);
        Assert.Equal(1f, roof.Get<CameraOccluder>().Fade);
        Assert.Throws<ArgumentOutOfRangeException>(() => occluders.SetGroupHidden(65, true));
        _ = house;
    }

    [Fact]
    public void Occluder_math_tests_segments_against_boxes_and_spheres()
    {
        Assert.True(OccluderMath.SegmentHitsBox(new Vector3(-5, 0, 0), new Vector3(5, 0, 0), Vector3.Zero, Vector3.One));
        Assert.False(OccluderMath.SegmentHitsBox(new Vector3(-5, 2, 0), new Vector3(5, 2, 0), Vector3.Zero, Vector3.One));
        Assert.False(OccluderMath.SegmentHitsBox(new Vector3(-5, 0, 0), new Vector3(-2, 0, 0), Vector3.Zero, Vector3.One)); // stops short
        Assert.True(OccluderMath.SegmentHitsSphere(new Vector3(-5, 0.9f, 0), new Vector3(5, 0.9f, 0), Vector3.Zero, 1f));
        Assert.False(OccluderMath.SegmentHitsSphere(new Vector3(-5, 1.1f, 0), new Vector3(5, 1.1f, 0), Vector3.Zero, 1f));
        Assert.Equal(0.5f, OccluderMath.Step(0f, 1f, 0.5f, 0.25f), 4);
        Assert.Equal(1f, OccluderMath.Step(0f, 1f, 0f, 0.01f));
        // LOD crossfade codes keep their side of the pattern and scale by the fade.
        var half = 1f - 128 / 255f;
        Assert.Equal(LodMath.FadeCode(half, false), LodMath.WithOccluderFade(LodMath.FadeCode(1f, false), 128));
        Assert.Equal(LodMath.FadeCode(64 / 127f * half, true), LodMath.WithOccluderFade(LodMath.FadeCode(0.5f, true), 128));
        Assert.Equal(0, LodMath.WithOccluderFade(LodMath.FadeCode(1f, false), 255)); // gone
        Assert.Equal(LodMath.FadeCode(0.8f, false), LodMath.WithOccluderFade(LodMath.FadeCode(0.8f, false), 0));
    }

    // ---------------------------------------------------------------- shake

    [Fact]
    public void Shake_noise_is_seeded_smooth_and_bounded()
    {
        for (var i = 0; i < 200; i++)
        {
            var t = i * 0.137f;
            Assert.Equal(ShakeNoise.Sample(7, 2, t), ShakeNoise.Sample(7, 2, t));
            Assert.InRange(ShakeNoise.Sample(7, 2, t), -1f, 1f);
            Assert.True(MathF.Abs(ShakeNoise.Sample(7, 2, t + 0.01f) - ShakeNoise.Sample(7, 2, t)) < 0.1f); // smooth
        }
        var differs = 0;
        for (var i = 0; i < 20; i++) if (ShakeNoise.Sample(7, 0, i + 0.5f) != ShakeNoise.Sample(8, 0, i + 0.5f)) differs++;
        Assert.True(differs > 15);
    }

    [Fact]
    public void Shake_is_deterministic_decays_and_leaves_the_transform_alone()
    {
        Matrix4x4[] Run()
        {
            var app = new App(new AppConfig { FixedHz = 60 });
            app.AddSystem(Phase.PostUpdate, new CameraShakeSystem(), SystemOrder.Engine + 60);
            app.Startup();
            var camera = app.World.CreateEntity(new Transform3D(new Vector3(1, 2, 3)), new CameraShake { Seed = 99 });
            app.Update(Dt);
            camera.Get<CameraShake>().AddTrauma(0.8f);
            var frames = new Matrix4x4[90];
            for (var i = 0; i < frames.Length; i++)
            {
                app.Update(Dt);
                frames[i] = camera.Get<RenderMatrix>().Value;
                Assert.Equal(new Vector3(1, 2, 3), camera.Get<Transform3D>().Position);
            }
            Assert.Equal(0f, camera.Get<CameraShake>().Trauma); // 0.8 decays in 0.8 s
            return frames;
        }

        var a = Run();
        var b = Run();
        Assert.Equal(a, b);
        Assert.NotEqual(new Vector3(1, 2, 3), a[5].Translation); // it shook
        Assert.Equal(new Vector3(1, 2, 3), a[^1].Translation); // and settled
    }
}

using System.Numerics;
using static Box2D.NET.B2Types;
using static Yeti.Physics2D.Tests.Kit2D;

namespace Yeti.Physics2D.Tests;

/// <summary><see cref="Physics2DConfig"/>: defaults equal the values that were hard-coded before M11, and bad values are rejected.</summary>
public class Config2DTests
{
    [Fact]
    public void Defaults_are_the_documented_values()
    {
        var c = new Physics2DConfig();
        Assert.Equal(new Vector2(0, 980), c.Gravity);
        Assert.Equal(32f, c.PixelsPerMeter);
        Assert.Equal(4, c.SubSteps);
        Assert.True(c.EnableSleep);
        Assert.True(c.EnableContinuous);
        Assert.Equal(CombineMode2D.GeometricMean, c.FrictionCombine);
        Assert.Equal(CombineMode2D.Maximum, c.RestitutionCombine);
        Assert.Equal(30f, c.ContactHertz);
        Assert.Equal(10f, c.ContactDampingRatio);
        Assert.Null(c.ContactPushSpeed);
        Assert.Null(c.RestitutionThreshold);
        Assert.Null(c.MaxLinearSpeed);
        Assert.True(c.TileCollision);
    }

    [Fact]
    public void Defaults_match_the_Box2D_world_defaults_the_engine_used_before()
    {
        var c = new Physics2DConfig();
        var def = b2DefaultWorldDef();
        Assert.Equal(def.contactHertz, c.ContactHertz);
        Assert.Equal(def.contactDampingRatio, c.ContactDampingRatio);
        Assert.Equal(def.enableSleep, c.EnableSleep);
        Assert.Equal(def.enableContinuous, c.EnableContinuous);
        // The null settings keep Box2D's values, which the docs state in meters.
        Assert.Equal(3f, def.contactSpeed, 1e-5f);
        Assert.Equal(1f, def.restitutionThreshold, 1e-5f);
        Assert.Equal(400f, def.maximumLinearSpeed, 1e-3f);
    }

    public static TheoryData<string, Physics2DConfig> BadConfigs => new()
    {
        { "ppm zero", new Physics2DConfig { PixelsPerMeter = 0 } },
        { "ppm negative", new Physics2DConfig { PixelsPerMeter = -1 } },
        { "ppm nan", new Physics2DConfig { PixelsPerMeter = float.NaN } },
        { "ppm inf", new Physics2DConfig { PixelsPerMeter = float.PositiveInfinity } },
        { "substeps", new Physics2DConfig { SubSteps = 0 } },
        { "hertz zero", new Physics2DConfig { ContactHertz = 0 } },
        { "hertz nan", new Physics2DConfig { ContactHertz = float.NaN } },
        { "damping negative", new Physics2DConfig { ContactDampingRatio = -0.1f } },
        { "damping inf", new Physics2DConfig { ContactDampingRatio = float.PositiveInfinity } },
        { "push zero", new Physics2DConfig { ContactPushSpeed = 0 } },
        { "push nan", new Physics2DConfig { ContactPushSpeed = float.NaN } },
        { "restitution threshold negative", new Physics2DConfig { RestitutionThreshold = -1 } },
        { "max speed zero", new Physics2DConfig { MaxLinearSpeed = 0 } },
    };

    [Theory, MemberData(nameof(BadConfigs))]
    public void Plugin_rejects_bad_config(string name, Physics2DConfig config)
    {
        _ = name;
        Assert.Throws<ArgumentOutOfRangeException>(() => new Physics2DPlugin(config));
    }

    [Fact]
    public void Edge_values_are_accepted()
    {
        _ = new Physics2DPlugin(new Physics2DConfig { ContactDampingRatio = 0, RestitutionThreshold = 0, SubSteps = 1 });
        _ = new Physics2DPlugin(null);
    }

    [Fact]
    public void Config_is_copied_so_later_edits_do_not_apply()
    {
        var config = new Physics2DConfig { PixelsPerMeter = 50 };
        var app = new App(new AppConfig { FixedHz = 60 });
        app.AddPlugin(new Physics2DPlugin(config));
        config.PixelsPerMeter = 10;
        config.Gravity = Vector2.Zero;
        app.Startup();
        Assert.Equal(50f, app.Physics().PixelsPerMeter);
        Assert.Equal(980f, app.Physics().Gravity.Y, 1e-3f);
    }

    [Fact]
    public void A_second_plugin_instance_is_ignored_and_the_first_config_wins()
    {
        var app = new App();
        app.AddPlugin(new Physics2DPlugin(new Physics2DConfig { PixelsPerMeter = 20 }));
        app.AddPlugin(new Physics2DPlugin(new Physics2DConfig { PixelsPerMeter = 99 }));
        Assert.Equal(20f, app.Physics().PixelsPerMeter);
    }

    [Fact]
    public void Push_speed_threshold_and_max_speed_are_applied_in_pixels()
    {
        // A 100 px/s cap (about 3 m/s at 32 px/m) stops a fast body at the cap.
        var app = NewApp(new Physics2DConfig { MaxLinearSpeed = 100 });
        var box = app.Body(Vector2.Zero, new RigidBody2D { GravityScale = 0 }, Collider2D.Box(new Vector2(10, 10)));
        app.Physics().SetVelocity(box, new Vector2(1000, 0));
        app.Step(10);
        Assert.InRange(app.Physics().GetVelocity(box).X, 99f, 100.5f);

        // A high restitution threshold: a bouncy ball dropped a short way doesn't bounce.
        app = NewApp(new Physics2DConfig { RestitutionThreshold = 10000 });
        app.Ground();
        var ball = app.Body(Vector2.Zero, RigidBody2D.Dynamic, Collider2D.Circle(10) with { Restitution = 1 });
        var maxUp = 0f;
        for (var i = 0; i < 90; i++)
        {
            app.Step();
            maxUp = MathF.Max(maxUp, -app.Physics().GetVelocity(ball).Y);
        }
        Assert.True(maxUp < 30, $"no bounce expected below the threshold, peak {maxUp}");
    }

    [Fact]
    public void Worlds_can_be_created_stepped_and_destroyed_on_many_threads_at_once()
    {
        // Regression: Box2D.NET's world table isn't thread-safe; creation and destruction are serialized.
        Parallel.For(0, 16, new ParallelOptions { MaxDegreeOfParallelism = 8 }, _ =>
        {
            for (var round = 0; round < 4; round++)
            {
                var app = NewApp();
                app.Ground();
                var box = app.Box(Vector2.Zero);
                app.Step(30);
                Assert.True(box.Pos().Y > 10);
                app.Shutdown();
            }
        });
    }
}

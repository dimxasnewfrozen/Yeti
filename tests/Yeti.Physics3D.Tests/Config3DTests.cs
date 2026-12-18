using System.Numerics;
using static Yeti.Physics3D.Tests.Kit3D;

namespace Yeti.Physics3D.Tests;

/// <summary><see cref="Physics3DConfig"/>: defaults equal the values hard-coded before M11, and bad values are rejected.</summary>
public class Config3DTests
{
    [Fact]
    public void Defaults_are_the_previous_hard_coded_values()
    {
        var c = new Physics3DConfig();
        Assert.Equal(new Vector3(0, -9.81f, 0), c.Gravity);
        Assert.Equal(4, c.SubSteps);
        Assert.Equal(1, c.WorkerCount);
        Assert.True(c.EnableSleep);
        Assert.Equal(0.01f, c.SleepThreshold);
        Assert.Equal(2, c.SolverIterations);
        Assert.Equal(CombineMode3D.GeometricMean, c.FrictionCombine);
        Assert.Equal(CombineMode3D.Maximum, c.RestitutionCombine);
        Assert.Equal(30f, c.ContactFrequency);
        Assert.Equal(1f, c.ContactDampingRatio);
        Assert.Equal(2f, c.MaxRecoveryVelocity);
        Assert.Equal(0.005f, c.ContactBeginDistance); // D-020's hysteresis: begin within 5 mm ...
        Assert.Equal(0.05f, c.ContactEndDistance);    // ... end past 50 mm
        Assert.Equal(30f, c.JointFrequency);
        Assert.Equal(1f, c.JointDampingRatio);
    }

    public static TheoryData<string, Physics3DConfig> BadConfigs => new()
    {
        { "substeps", new Physics3DConfig { SubSteps = 0 } },
        { "workers", new Physics3DConfig { WorkerCount = 0 } },
        { "gravity nan", new Physics3DConfig { Gravity = new Vector3(0, float.NaN, 0) } },
        { "gravity inf", new Physics3DConfig { Gravity = new Vector3(float.PositiveInfinity, 0, 0) } },
        { "iterations", new Physics3DConfig { SolverIterations = 0 } },
        { "contact frequency", new Physics3DConfig { ContactFrequency = 0 } },
        { "contact frequency nan", new Physics3DConfig { ContactFrequency = float.NaN } },
        { "recovery", new Physics3DConfig { MaxRecoveryVelocity = -1 } },
        { "joint frequency", new Physics3DConfig { JointFrequency = 0 } },
        { "contact damping", new Physics3DConfig { ContactDampingRatio = -0.1f } },
        { "joint damping", new Physics3DConfig { JointDampingRatio = float.NaN } },
        { "sleep threshold", new Physics3DConfig { SleepThreshold = -1 } },
        { "begin distance", new Physics3DConfig { ContactBeginDistance = -0.001f } },
        { "end below begin", new Physics3DConfig { ContactBeginDistance = 0.1f, ContactEndDistance = 0.05f } },
        { "end infinite", new Physics3DConfig { ContactEndDistance = float.PositiveInfinity } },
    };

    [Theory, MemberData(nameof(BadConfigs))]
    public void Plugin_rejects_bad_config(string name, Physics3DConfig config)
    {
        _ = name;
        Assert.Throws<ArgumentOutOfRangeException>(() => new Physics3DPlugin(config));
    }

    [Fact]
    public void Edge_values_are_accepted()
    {
        _ = new Physics3DPlugin(new Physics3DConfig
        {
            ContactDampingRatio = 0, JointDampingRatio = 0, SleepThreshold = 0, ContactBeginDistance = 0, ContactEndDistance = 0,
        });
        _ = new Physics3DPlugin(null);
    }

    [Fact]
    public void Config_is_copied_so_later_edits_do_not_apply()
    {
        var config = new Physics3DConfig { Gravity = new Vector3(0, -2, 0) };
        var app = new App(new AppConfig { FixedHz = 60 });
        app.AddPlugin(new Physics3DPlugin(config));
        config.Gravity = Vector3.Zero;
        app.Startup();
        Assert.Equal(-2f, app.Physics().Gravity.Y);
    }

    [Fact]
    public void Contact_hysteresis_distances_are_applied()
    {
        // With a 0.5 m end distance a cube lifted 0.3 m off the ground is still "touching".
        var app = NewApp(out var rec, new Physics3DConfig { ContactEndDistance = 0.5f });
        app.Ground();
        var cube = app.Body(new Vector3(0, 0.5f, 0), new RigidBody3D { GravityScale = 0 }, Collider3D.Box(Vector3.One));
        app.Step(10);
        Assert.Single(rec.Begin);
        cube.Get<Yeti.Transforms.Transform3D>().Position = new Vector3(0, 0.8f, 0);
        app.Step(10);
        Assert.Empty(rec.End);
        cube.Get<Yeti.Transforms.Transform3D>().Position = new Vector3(0, 1.5f, 0);
        app.Step(10);
        Assert.Single(rec.End);
    }
}

using System.Numerics;
using static Yeti.Physics3D.Tests.Kit3D;

namespace Yeti.Physics3D.Tests;

/// <summary>Contact policy (D-039): <see cref="PhysicsWorld3D.ContactFilter"/> and friction/restitution combine modes.</summary>
public class ContactPolicy3DTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void Filter_rejecting_a_pair_lets_it_pass_through(int workers)
    {
        var app = NewApp(out var rec, new Physics3DConfig { WorkerCount = workers });
        var ground = app.Ground();
        var ghost = app.Cube(new Vector3(-2, 1, 0));
        var solid = app.Cube(new Vector3(2, 1, 0));
        var calls = 0;
        app.Physics().ContactFilter = (a, b) =>
        {
            Interlocked.Increment(ref calls);
            return a != ghost && b != ghost;
        };
        app.Step(90);
        Assert.True(ghost.Pos().Y < -2, "the rejected cube falls through the ground");
        Assert.InRange(solid.Pos().Y, 0.45f, 0.55f);
        Assert.True(rec.Touched(solid, ground));
        Assert.False(rec.Touched(ghost, ground));
        Assert.True(calls > 0);
    }

    [Fact]
    public void Filter_does_not_apply_to_triggers()
    {
        var app = NewApp(out var rec);
        var trigger = app.Body(new Vector3(0, -2, 0), RigidBody3D.Static, Collider3D.Box(new Vector3(4, 1, 4)) with { IsTrigger = true });
        var cube = app.Cube(Vector3.Zero);
        var calls = 0;
        app.Physics().ContactFilter = (_, _) =>
        {
            calls++;
            return false;
        };
        app.Step(60);
        Assert.Contains(rec.Enter, e => e.Trigger == trigger && e.Other == cube);
        Assert.Equal(0, calls);
    }

    [Fact]
    public void Clearing_the_filter_restores_collisions()
    {
        var app = NewApp();
        app.Ground();
        app.Physics().ContactFilter = (_, _) => false;
        app.Physics().ContactFilter = null;
        var cube = app.Cube(new Vector3(0, 1, 0));
        app.Step(90);
        Assert.InRange(cube.Pos().Y, 0.45f, 0.55f);
    }

    [Theory]
    [InlineData(CombineMode3D.GeometricMean, true)]
    [InlineData(CombineMode3D.Average, false)]
    [InlineData(CombineMode3D.Minimum, true)]
    [InlineData(CombineMode3D.Maximum, false)]
    [InlineData(CombineMode3D.Multiply, true)]
    public void Friction_combine_modes(CombineMode3D mode, bool slides)
    {
        var app = NewApp(new Physics3DConfig { FrictionCombine = mode });
        app.Body(new Vector3(0, -0.5f, 0), RigidBody3D.Static, Collider3D.Box(new Vector3(100, 1, 100)) with { Friction = 0 });
        var cube = app.Body(new Vector3(0, 0.5f, 0), RigidBody3D.Dynamic, Collider3D.Box(Vector3.One) with { Friction = 1 });
        app.Step(20);
        app.Physics().SetVelocity(cube, new Vector3(4, 0, 0));
        app.Step(60);
        var vx = app.Physics().GetVelocity(cube).X;
        if (slides) Assert.InRange(vx, 3.8f, 4.05f);
        else Assert.InRange(vx, -0.05f, 0.05f);
    }

    [Theory]
    [InlineData(CombineMode3D.Maximum, true)]
    [InlineData(CombineMode3D.Average, true)]
    [InlineData(CombineMode3D.Minimum, false)]
    [InlineData(CombineMode3D.Multiply, false)]
    [InlineData(CombineMode3D.GeometricMean, false)]
    public void Restitution_combine_modes(CombineMode3D mode, bool bounces)
    {
        var app = NewApp(new Physics3DConfig { RestitutionCombine = mode });
        app.Ground();
        var ball = app.Body(new Vector3(0, 2, 0), RigidBody3D.Dynamic, Collider3D.Sphere(0.5f) with { Restitution = 1 });
        var maxUp = 0f;
        for (var i = 0; i < 90; i++)
        {
            app.Step();
            maxUp = MathF.Max(maxUp, app.Physics().GetVelocity(ball).Y);
        }
        if (bounces) Assert.True(maxUp > 1.5f, $"expected a bounce, peak upward speed {maxUp}");
        else Assert.True(maxUp < 0.5f, $"expected no bounce, peak upward speed {maxUp}");
    }
}

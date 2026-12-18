using System.Numerics;
using static Yeti.Physics2D.Tests.Kit2D;

namespace Yeti.Physics2D.Tests;

/// <summary>Contact policy (D-039): the per-pair <see cref="PhysicsWorld2D.ContactFilter"/> and friction/restitution combine modes.</summary>
public class ContactPolicy2DTests
{
    [Fact]
    public void Filter_rejecting_a_pair_lets_it_pass_through_and_is_asked_once_per_pair()
    {
        var app = NewApp(out var rec);
        var ground = app.Ground();
        var ghost = app.Box(new Vector2(-50, 0));
        var solid = app.Box(new Vector2(50, 0));
        var calls = new Dictionary<(Entity, Entity), int>();
        app.Physics().ContactFilter = (a, b) =>
        {
            var key = a.Id < b.Id ? (a, b) : (b, a);
            calls[key] = calls.GetValueOrDefault(key) + 1;
            return a != ghost && b != ghost;
        };
        app.Step(60);
        var key = ground.Id < solid.Id ? (ground, solid) : (solid, ground);
        var asked = calls[key];
        app.Step(120);

        Assert.True(ghost.Pos().Y > 150, "the rejected box falls through the ground");
        Assert.InRange(solid.Pos().Y, 79f, 80.5f);
        Assert.True(rec.Touched(solid, ground));
        Assert.False(rec.Touched(ghost, ground));
        // The answer is cached while the pair lasts: asked while the contact forms, never again while it rests.
        Assert.InRange(asked, 1, 4);
        Assert.Equal(asked, calls[key]);
    }

    [Fact]
    public void Filter_sees_both_entities_and_does_not_filter_triggers()
    {
        var app = NewApp(out var rec);
        var trigger = app.Body(new Vector2(0, 50), RigidBody2D.Static, Collider2D.Box(new Vector2(40, 40)) with { IsTrigger = true });
        var box = app.Box(Vector2.Zero);
        var asked = 0;
        app.Physics().ContactFilter = (_, _) =>
        {
            asked++;
            return false;
        };
        app.Step(30);
        Assert.Contains(rec.Enter, e => e.Trigger == trigger && e.Other == box);
        Assert.Equal(0, asked);
    }

    [Fact]
    public void Clearing_the_filter_lets_new_pairs_collide_again()
    {
        var app = NewApp(out var rec);
        var ground = app.Ground();
        app.Physics().ContactFilter = (_, _) => false;
        Assert.NotNull(app.Physics().ContactFilter);
        app.Physics().ContactFilter = null;
        Assert.Null(app.Physics().ContactFilter);
        var box = app.Box(Vector2.Zero);
        app.Step(90);
        Assert.True(rec.Touched(box, ground));
        Assert.InRange(box.Pos().Y, 79f, 80.5f);
    }

    [Theory]
    [InlineData(CombineMode2D.GeometricMean, true)] // sqrt(1 * 0) = 0
    [InlineData(CombineMode2D.Average, false)]      // 0.5
    [InlineData(CombineMode2D.Minimum, true)]       // 0
    [InlineData(CombineMode2D.Maximum, false)]      // 1
    [InlineData(CombineMode2D.Multiply, true)]      // 0
    public void Friction_combine_modes(CombineMode2D mode, bool slides)
    {
        var app = NewApp(new Physics2DConfig { FrictionCombine = mode });
        app.Body(new Vector2(0, 100), RigidBody2D.Static, Collider2D.Box(new Vector2(2000, 20)) with { Friction = 0 });
        var box = app.Body(new Vector2(0, 79.5f), RigidBody2D.Dynamic, Collider2D.Box(new Vector2(20, 20)) with { Friction = 1 });
        app.Step(10); // settle
        app.Physics().SetVelocity(box, new Vector2(200, 0));
        app.Step(60);
        var vx = app.Physics().GetVelocity(box).X;
        if (slides) Assert.InRange(vx, 190f, 201f);
        else Assert.InRange(vx, -1f, 1f);
    }

    [Theory]
    [InlineData(CombineMode2D.Maximum, true)]       // 1 (the default)
    [InlineData(CombineMode2D.Average, true)]       // 0.5
    [InlineData(CombineMode2D.Minimum, false)]      // 0
    [InlineData(CombineMode2D.Multiply, false)]     // 0
    [InlineData(CombineMode2D.GeometricMean, false)] // 0
    public void Restitution_combine_modes(CombineMode2D mode, bool bounces)
    {
        var app = NewApp(new Physics2DConfig { RestitutionCombine = mode });
        app.Ground(); // restitution 0
        var ball = app.Body(Vector2.Zero, RigidBody2D.Dynamic, Collider2D.Circle(10) with { Restitution = 1 });
        var maxUp = 0f;
        for (var i = 0; i < 90; i++)
        {
            app.Step();
            maxUp = MathF.Max(maxUp, -app.Physics().GetVelocity(ball).Y);
        }
        if (bounces) Assert.True(maxUp > 150, $"expected a bounce, peak upward speed {maxUp}");
        else Assert.True(maxUp < 30, $"expected no bounce, peak upward speed {maxUp}");
    }
}

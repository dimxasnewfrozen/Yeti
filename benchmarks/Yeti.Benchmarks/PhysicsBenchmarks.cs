using System.Numerics;
using BenchmarkDotNet.Attributes;
using Yeti.Physics2D;
using Yeti.Transforms;

namespace Yeti.Benchmarks;

/// <summary>Layouts for <see cref="PhysicsFollowBenchmarks"/>.</summary>
public enum FollowScene
{
    /// <summary>1,000 static boxes at the root: the parent check finds no parent.</summary>
    Unparented,
    /// <summary>1,000 static boxes under 100 kinematic bodies at rest: every child's parent chain is checked, none moved.</summary>
    ParentsAtRest,
    /// <summary>1,000 static boxes under 100 moving kinematic bodies: every child is re-pushed each step.</summary>
    ParentsMoving,
}

/// <summary>
/// One <see cref="Phase.FixedUpdate"/> of the 2D physics world, measuring what static and kinematic children
/// following their parents costs (<c>PhysicsWorld2D.FollowParents</c> and <c>ParentMoved</c>, M15).
/// </summary>
[MemoryDiagnoser]
public class PhysicsFollowBenchmarks
{
    private const int Parents = 100;
    private const int ChildrenEach = 10;

    private App _app = null!;
    private float _delta;

    /// <summary>The layout.</summary>
    [Params(FollowScene.Unparented, FollowScene.ParentsAtRest, FollowScene.ParentsMoving)]
    public FollowScene Scene { get; set; }

    /// <summary>Builds the scene and runs a few steps so every body exists and is synced.</summary>
    [GlobalSetup]
    public void Setup()
    {
        _app = new App(new AppConfig { FixedHz = 60 });
        _app.AddPlugin(new Physics2DPlugin(new Physics2DConfig { Gravity = Vector2.Zero }));
        var world = _app.World;
        var parents = new List<Entity>();
        for (var p = 0; p < Parents; p++)
        {
            Entity parent = default;
            if (Scene != FollowScene.Unparented)
            {
                parent = world.CreateEntity(new Transform2D(new Vector2(p * 200f, 0)), RigidBody2D.Kinematic, Collider2D.Box(new Vector2(10, 10)));
                parents.Add(parent);
            }
            for (var c = 0; c < ChildrenEach; c++)
            {
                var child = world.CreateEntity(new Transform2D(new Vector2(p * 200f + c * 15f, 50)), RigidBody2D.Static, Collider2D.Box(new Vector2(10, 10)));
                if (Scene != FollowScene.Unparented) parent.AddChild(child);
            }
        }
        _app.Startup();
        for (var i = 0; i < 3; i++) _app.Update(_app.Time.FixedDelta);
        if (Scene == FollowScene.ParentsMoving)
        {
            var physics = _app.Resources.Get<PhysicsWorld2D>();
            foreach (var parent in parents) physics.SetVelocity(parent, new Vector2(30, 0));
            _app.Update(_app.Time.FixedDelta);
        }
        _delta = (float)_app.Time.FixedDelta;
    }

    /// <summary>Releases the app.</summary>
    [GlobalCleanup]
    public void Cleanup() => _app.Shutdown();

    /// <summary>Runs the FixedUpdate phase once (one physics step).</summary>
    [Benchmark]
    public void FixedStep() => _app.RunPhase(Phase.FixedUpdate, _delta);
}

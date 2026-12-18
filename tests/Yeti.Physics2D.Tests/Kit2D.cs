using System.Numerics;
using Yeti.Scripting;
using Yeti.Transforms;

namespace Yeti.Physics2D.Tests;

/// <summary>Shared helpers for the Physics2D tests: a headless app stepped one fixed step at a time.</summary>
internal static class Kit2D
{
    public const double Dt = 1.0 / 60;

    /// <summary>Copies every step's events; added after the plugin, so it sees that step's events.</summary>
    public sealed class Recorder(CollisionEvents2D events) : GameSystem
    {
        public readonly List<ContactEvent2D> Begin = [], End = [];
        public readonly List<TriggerEvent2D> Enter = [], Exit = [];
        public readonly List<JointBrokenEvent2D> Broken = [];

        protected override void OnUpdate()
        {
            foreach (var e in events.Begin) Begin.Add(e);
            foreach (var e in events.End) End.Add(e);
            foreach (var e in events.TriggerEnter) Enter.Add(e);
            foreach (var e in events.TriggerExit) Exit.Add(e);
            foreach (var e in events.JointBroken) Broken.Add(e);
        }

        public void Clear()
        {
            Begin.Clear();
            End.Clear();
            Enter.Clear();
            Exit.Clear();
            Broken.Clear();
        }

        public bool Touched(Entity a, Entity b) =>
            Begin.Exists(e => (e.A == a && e.B == b) || (e.A == b && e.B == a));
    }

    public static App NewApp(out Recorder recorder, Physics2DConfig? config = null)
    {
        var app = new App(new AppConfig { FixedHz = 60 });
        app.AddPlugin(new Physics2DPlugin(config));
        recorder = new Recorder(app.Resources.Get<CollisionEvents2D>());
        app.AddSystem(Phase.FixedUpdate, recorder);
        app.Startup();
        return app;
    }

    public static App NewApp(Physics2DConfig? config = null) => NewApp(out _, config);

    public static PhysicsWorld2D Physics(this App app) => app.Resources.Get<PhysicsWorld2D>();

    public static ScriptRunner Scripts(this App app) => app.Resources.Get<ScriptRunner>();

    /// <summary>Runs exactly <paramref name="steps"/> fixed steps.</summary>
    public static void Step(this App app, int steps = 1)
    {
        var target = app.Time.FixedTick + steps;
        while (app.Time.FixedTick < target) app.Update(Dt);
    }

    public static Entity Body(this App app, Vector2 position, RigidBody2D body, Collider2D collider) =>
        app.World.CreateEntity(new Transform2D(position), body, collider);

    /// <summary>A 400 x 20 static box whose top is at y = 90.</summary>
    public static Entity Ground(this App app) =>
        app.Body(new Vector2(0, 100), RigidBody2D.Static, Collider2D.Box(new Vector2(400, 20)));

    public static Entity Box(this App app, Vector2 position, float size = 20) =>
        app.Body(position, RigidBody2D.Dynamic, Collider2D.Box(new Vector2(size, size)));

    public static Vector2 Pos(this Entity e) => e.Get<Transform2D>().Position;

    public static float Rot(this Entity e) => e.Get<Transform2D>().Rotation;

    /// <summary>Wraps an angle into (-pi, pi].</summary>
    public static float Wrap(float a) => MathF.IEEERemainder(a, MathF.Tau);
}
